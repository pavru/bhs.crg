using System.Data;
using System.Data.Common;
using System.IO.Compression;
using System.Reflection;
using System.Text.Json;
using BHS.CRG.Application.Backup;
using BHS.CRG.Application.Catalog;
using BHS.CRG.Application.Common;
using BHS.CRG.Domain.Storage;
using BHS.CRG.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;

namespace BHS.CRG.Infrastructure.Backup;

public partial class BackupService(AppDbContext db, IBlobStorage blob, ILogger<BackupService> logger,
    BHS.CRG.Application.Activity.IActivityLog journal, IModuleSchemaBackup modules,
    BHS.CRG.Application.Periods.IPeriodClosures periods,
    BHS.CRG.Application.Objects.IRecordArchive archive, BHS.CRG.Application.Settings.IAppSettingCatalog settingKeys,
    BHS.CRG.Application.Recognition.RecognitionProfileCatalog recognition,
    BHS.CRG.Application.Settings.IAccountingCurrencyLock currencyLock,
    BHS.CRG.Application.Settings.IModuleSettingRestoreGuard settingGuard,
    IRestoreAftercare aftercare,
    BHS.CRG.Application.Objects.IRecordHolders holders, FieldTypeDeclarations? fieldTypeDeclarations = null,
    CatalogTypeReplacementLock? catalogTypeReplacement = null)
{
    private readonly FieldTypeDeclarations _fieldTypes = fieldTypeDeclarations ?? FieldTypeDeclarations.Core;
    private readonly InstanceIdentityStore _identity = new(db, journal);

    /// <summary>
    /// Владелец восстанавливаемого профиля распознавания — по каталогу ЭТОЙ сборки, а не из копии
    /// (ревью PR #1254). Копия помнит владельца на день снятия, а вид мог сменить хозяина: «Счёт на
    /// оплату» переехал от ядра к модулю счетов (issue #1077), и правленый профиль из прежней копии
    /// вернулся бы подписанным «core» — виден в списке под «Общие», а на чтение отвечает «модуль
    /// выключен». Сидер приводит владельца при старте, но после восстановления он не запускается.
    /// Каталог не знает — оставляем, что было: это честнее выдуманного владельца.
    /// </summary>
    private string RecognitionOwner(BackupRecognitionProfile item, Domain.Recognition.RecognitionProfileKind kind) =>
        (item is { IsBuiltIn: true, Code: { } code } ? recognition.Find(code)?.Owner : recognition.OwnerOfKind(kind)?.Code)
        ?? item.Module ?? "";

    // v2 (issue #84): общие данные теперь DomainObject (без документной фасеты). Старые копии (v1)
    // несовместимы — чистый разрыв (решение пользователя): импорт отклоняется.
    public const int CurrentSchemaVersion = 2;

    /// <summary>
    /// Версия сборки, которой сделана копия. Поле манифеста существует ровно для разбора «чем это
    /// снято», и константа в коде («1.0.0», не менявшаяся с первых версий) делала его бесполезным:
    /// все копии выглядели одинаково, независимо от того, какой сборкой сняты.
    ///
    /// Читаем из СВОЕЙ сборки, а не из входной: версия у всех проектов решения одна
    /// (Directory.Build.props), а входной сборкой под тестовым хостом оказывается прогонщик тестов —
    /// и в манифест уехала бы его версия вместо нашей.
    /// </summary>
    public static string CurrentAppVersion { get; } =
        typeof(BackupService).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion.Split('+', 2)[0]
        ?? "0.0.0";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    // ── Export ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Снять копию в файл по заданному пути (issue #831). Основной путь: так копия ложится в
    /// каталог на сервере, откуда её и восстанавливают, не пересекая сеть.
    /// </summary>
    /// <param name="path">Куда писать. Вызывающий пишет во временный файл и переименовывает его —
    /// прерванный экспорт не должен оставлять в каталоге огрызок, неотличимый от копии.</param>
    /// <param name="progress">Отчёт «сколько файлов из скольких» для фоновой задачи; null — молча.</param>
    public async Task<BackupSummary> ExportToFileAsync(
        string path, BackupScope scope = BackupScope.Configuration,
        Func<int, int, Task>? progress = null, CancellationToken ct = default)
    {
        var warnings = new List<string>();
        var manifest = await BuildManifestAsync(scope, warnings, ct);

        // Архив собирается на ДИСКЕ, а не в памяти. Пока копия несла только ассеты шаблонов, это
        // были единицы мегабайт и MemoryStream ничего не стоил. С библиотекой качества (issue #687)
        // размер задаётся числом сертификатов и растёт годами: MemoryStream удваивает буфер, то есть
        // на пике держит около двух объёмов архива в куче больших объектов, и упирается в
        // int.MaxValue — причём отказ пришёл бы ровно тогда, когда копия нужнее всего.
        await using var file = new FileStream(
            path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            bufferSize: 81920, FileOptions.Asynchronous);

        var selection = SelectBlobs(manifest, warnings);
        LogScanFindings(selection);
        var blobPaths = selection.Paths;
        var summary = BuildSummary(manifest, blobPaths.Count, warnings);
        var missingBlobs = new HashSet<string>(StringComparer.Ordinal);

        using (var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
        {
            // Write manifest.json
            var manifestEntry = zip.CreateEntry("manifest.json", CompressionLevel.Fastest);
            await using (var w = manifestEntry.Open())
                await JsonSerializer.SerializeAsync(w, manifest, JsonOptions, ct);

            // Write binary blobs
            var done = 0;
            foreach (var blobPath in blobPaths)
            {
                // Пропуском прощается только отказ ОТКРЫТЬ файл, которого в хранилище НЕТ, и под catch
                // стоит одно это: запись в архиве заводится после, так что пропущенный файл не оставляет в
                // архиве ничего. На этом держится оценка веса (MeasureAsync): нет файла — нет ни
                // байтов, ни заголовка (issue #1425). Отказ посреди переноса в архив пропуском не
                // считается и роняет экспорт: запись к тому времени заведена, и обрезанный файл
                // восстановление выдало бы за целый.
                Stream? blobStream = null;
                try
                {
                    blobStream = await blob.DownloadAsync(blobPath, BlobOwner.Any, ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    // Пропуском — только «объекта нет»; отказ хранилища роняет копию (issue #1534).
                    await EnsureAbsentAsync(blobPath, ex, ct);
                    logger.LogWarning(ex, "Бинарный файл отсутствует в хранилище при экспорте бэкапа: {BlobPath}", blobPath);
                    missingBlobs.Add(blobPath);
                }

                // await using, а не голый вызов: поток от хранилища держит соединение, и до
                // issue #687 их было по числу ассетов шаблона — единицы. Теперь их по числу
                // сертификатов в библиотеке, и неосвобождённые ответы исчерпают пул соединений
                // клиента MinIO — экспорт не упадёт, а повиснет, что разбирать заметно труднее.
                if (blobStream is not null)
                    await using (blobStream)
                    {
                        var entry = zip.CreateEntry($"blobs/{blobPath}", CompressionLevel.NoCompression);
                        await using var ew = entry.Open();
                        await blobStream.CopyToAsync(ew, ct);
                    }

                done++;
                if (progress is not null) await progress(done, blobPaths.Count);
            }

            WarnAboutScan(selection, missingBlobs, warnings);
            WarnAboutMissingBlobs(selection, missingBlobs, manifest, warnings);

            // Паспорт пишем ПОСЛЕДНИМ, хотя читается он первым: до конца прогона по блобам не
            // известно, чего в хранилище не оказалось, а поле «что пропущено» заведено именно
            // затем, чтобы узнать это при снятии копии, а не при восстановлении. Порядок записей
            // в архиве на чтение не влияет — оглавление zip лежит в конце файла.
            summary = summary with { Warnings = warnings.Count > 0 ? warnings.ToArray() : null };
            await BackupFileStore.WriteSummaryAsync(zip, summary, ct);
        }

        return summary;
    }

    private async Task<BackupManifest> WithFileOwnersAsync(BackupManifest manifest, CancellationToken ct)
    {
        var sectionOwners = FileOwners(manifest);
        if (sectionOwners.Count == 0) return manifest;

        var paths = sectionOwners.Keys.ToArray();
        var registry = await db.BlobRegistry.AsNoTracking().Where(file => paths.Contains(file.Path))
            .Select(file => new { file.Path, file.Owner }).ToListAsync(ct);
        var overrides = registry.Where(file => sectionOwners[file.Path] != file.Owner)
            .ToDictionary(file => file.Path, file => file.Owner, StringComparer.Ordinal);
        return manifest with { FileOwnerOverrides = overrides.Count == 0 ? null : overrides };
    }

    /// <summary>
    /// Копия одним потоком, без каталога на сервере. Прямого потребителя у этой формы больше нет —
    /// экспорт идёт фоновой задачей в каталог (issue #831), — но она остаётся точкой, на которой
    /// стоят тесты round-trip: путь внутри тот же самый, отличается только место записи.
    /// </summary>
    public async Task<(Stream ZipStream, string FileName)> ExportAsync(
        BackupScope scope = BackupScope.Configuration, CancellationToken ct = default)
    {
        var path = Path.Combine(Path.GetTempPath(), $"crg-backup-{Guid.NewGuid():N}.zip");
        var summary = await ExportToFileAsync(path, scope, null, ct);

        // DeleteOnClose: файл исчезает, как только поток закроют — отдельной уборки не нужно, и она
        // не потеряется при разрыве соединения.
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None,
            bufferSize: 81920, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
        return (stream, BackupFileStore.BuildFileName(summary.CreatedAt, summary.AppVersion));
    }

    /// <summary>
    /// Паспорт копии: чем снята, когда и что внутри. Счёт разделов — то, что список копий
    /// показывает как «состав»; названия здесь, а не на клиенте, потому что новый раздел копии
    /// добавляется здесь же и не должен требовать правки в двух местах.
    /// </summary>
    private static BackupSummary BuildSummary(
        BackupManifest manifest, int blobCount, IReadOnlyList<string> warnings)
    {
        BackupSectionCount[] sections =
        [
            new("Типы документов", manifest.DocumentTypes.Length),
            new("Шаблоны", manifest.Templates.Length),
            new("Ассеты шаблонов", manifest.TemplateAssets?.Length ?? 0),
            new("Справочник", manifest.CatalogEntities.Length),
            new("Общие данные", manifest.CommonDataEntries.Length),
            new("Примитивные типы", manifest.PrimitiveTypes?.Length ?? 0),
            new("Перечисления", manifest.EnumTypes?.Length ?? 0),
            new("Профили распознавания", manifest.RecognitionProfiles?.Length ?? 0),
            new("Шаблоны маппинга", manifest.DataSetBindingTemplates?.Length ?? 0),
            new("Рецепты обработки", manifest.DataSetProcessingTemplates?.Length ?? 0),
            new("Алиасы сверки", manifest.ReconciliationAliases?.Length ?? 0),
            new("Документы качества", manifest.QualityDocuments?.Length ?? 0),
            new("Файлы библиотеки Typst", manifest.TypstUserLibFiles?.Count ?? 0),
            new("Журнал действий", manifest.ActivityLog?.Length ?? 0),
            // Проектные данные (issue #833) — в полной копии.
            new("Стройки", manifest.Constructions?.Length ?? 0),
            new("Разделы", manifest.Sections?.Length ?? 0),
            new("Комплекты", manifest.DocumentSets?.Length ?? 0),
            new("Строки плана", manifest.DocumentSetPlans?.Length ?? 0),
            new("Позиции перечня работ", manifest.WorkPlanItems?.Length ?? 0),
            new("Документы комплектов", manifest.Documents?.Length ?? 0),
            new("Выпущенные файлы", manifest.Documents?.Sum(d => d.GeneratedFiles.Length) ?? 0),
            new("Наборы данных", manifest.DataSetFiles?.Length ?? 0),
            new("Источники данных", manifest.DataSetSources?.Length ?? 0),
            new("Привязки наборов", manifest.DataSetBindings?.Length ?? 0),
            new("Сверки", manifest.Reconciliations?.Length ?? 0),
            new("Связки с материалами", manifest.MaterialQualityLinks?.Length ?? 0),
            new("Закрытия периода", manifest.PeriodClosures?.Length ?? 0),
            new("Источники номенклатуры 1С", manifest.OnecNomenclature?.Sources.Length ?? 0),
            new("Группы видов работ", manifest.WorkTypeGroups?.Groups.Length ?? 0),
            new("Локальные группы номенклатуры", manifest.NomenclatureGroups?.Groups.Length ?? 0),
            new("Назначения групп номенклатуры", manifest.NomenclatureGroups?.Memberships.Length ?? 0),
            new("Общие представления таблиц", manifest.TableViews?.Length ?? 0),
            new("Профили печати", manifest.PrintProfiles?.Length ?? 0),
        ];

        // Схемы модулей (issue #1073): состав перечисляется НАЙДЕННЫМ, таблица за таблицей. Имён
        // таблиц модуля ядро не знает и знать не должно — поэтому строки паспорта строятся из
        // самой копии, а не из списка выше.
        BackupSectionCount[] moduleSections = [.. (manifest.ModuleData ?? [])
            .SelectMany(m => m.Tables.Select(t =>
                new BackupSectionCount($"Модуль «{m.Module}»: {t.Table}", t.Rows.Length)))];

        return new BackupSummary(
            manifest.SchemaVersion, manifest.AppVersion, manifest.CreatedAt,
            blobCount, sections.Concat(moduleSections).Where(s => s.Count > 0).ToArray(),
            manifest.IncludesProjectData == true,
            warnings.Count > 0 ? warnings.ToArray() : null,
            // Число, а не признак: ноль — «файлы модулей копия брала, их не было», null — «не брала».
            ModuleBlobCount: manifest.ModuleData?.Any(m => m.Files is not null) == true
                ? manifest.ModuleData.SelectMany(m => m.Files ?? []).Distinct(StringComparer.Ordinal).Count()
                : null);
    }

    // ── Оценка размера ────────────────────────────────────────────────────────

    /// <summary>
    /// Сколько будет весить копия, снятая прямо сейчас, — не снимая её (issue #711), и в каком
    /// составе (issue #833: составов два — настройка и настройка вместе с проектной работой).
    ///
    /// Зачем вообще. Восстановление отказывает на архиве больше предела, а экспорт про этот предел
    /// не знал вовсе и молча отдавал архив любого размера. Пока копия несла ассеты шаблонов,
    /// разойтись этим числам было негде; с библиотекой качества (issue #687) вес задаётся тем,
    /// сколько сертификатов накопилось, и растёт годами. Система исправно делала бы копии, которые
    /// сама же откажется принять, а узнали бы об этом при восстановлении — то есть после аварии,
    /// когда выбора уже нет.
    ///
    /// <para><b>Почему это оценка, а не выдумка.</b> Манифест сериализуется через тот же Deflate и с
    /// тем же уровнем, что и запись в архив, — считаем сжатый размер, а не исходный. Разница здесь
    /// не косметическая: в общих данных лежат картинки в base64, и несжатый объём завышал бы вес в
    /// разы, то есть тревога приходила бы задолго до повода. Сканы кладутся в архив БЕЗ сжатия,
    /// поэтому сумма их размеров — точное значение, а не приближение.</para>
    ///
    /// <para>Стоит это одного построения манифеста и по запросу размера на каждый блоб (HEAD, без
    /// выкачивания содержимого). Поэтому вызывается по требованию — с раскрытого раздела настроек,
    /// а не при каждой загрузке страницы.</para>
    /// </summary>
    public async Task<BackupSizeEstimate> EstimateSizeAsync(
        long limitBytes, BackupScope scope = BackupScope.Configuration, CancellationToken ct = default)
    {
        // Считаем ТОЛЬКО запрошенный состав. Полный манифест — это все объекты с их данными и все
        // источники наборов ВМЕСТЕ С КЭШЕМ разбора; держать его в памяти ради строки на экране
        // настроек можно лишь тогда, когда именно этот состав человек и выбрал. Пока выбрана
        // «настройка», проектные данные не читаются вовсе — как и до issue #833.
        //
        // Предупреждения собираются, хотя на экран не идут: они лежат в паспорте копии, а паспорт —
        // запись архива и весит. Пустой список вместо них занижал оценку на каждое предупреждение
        // (ревью PR #1408) — длинные кириллические фразы, по сотне байт после сжатия.
        var warnings = new List<string>();
        var manifest = await BuildManifestAsync(scope, warnings, ct);
        return new BackupSizeEstimate(
            scope.ToString(),
            await MeasureAsync(manifest, warnings, ct),
            limitBytes);
    }

    /// <summary>Вес одного состава: сжатый манифест плюс блобы как есть плюс заголовки записей.</summary>
    /// <param name="warnings">Предупреждения, собранные при построении манифеста; сюда же ложатся
    /// предупреждения сбора путей и пропавших файлов — в том порядке, что у настоящей копии.</param>
    private async Task<BackupSizeVariant> MeasureAsync(
        BackupManifest manifest, List<string> warnings, CancellationToken ct)
    {
        var counter = new CountingStream();
        await using (var deflate = new DeflateStream(counter, CompressionLevel.Fastest, leaveOpen: true))
            await JsonSerializer.SerializeAsync(deflate, manifest, JsonOptions, ct);
        var manifestBytes = counter.Written;

        var selection = SelectBlobs(manifest, warnings);
        var paths = selection.Paths;
        var overhead = EntryOverhead("manifest.json") + EntryOverhead(BackupFileStore.SummaryEntryName);

        long blobBytes = 0;
        var missing = new HashSet<string>(StringComparer.Ordinal);
        var byModule = new Dictionary<string, (long Bytes, int Count)>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            // null — только «объекта нет»; отказ хранилища — отказ оценки (issue #1427), а не копия,
            // в которой пропало всё. Даже отказ по одному объекту: хранилище, отказывающее в файле,
            // — то, что администратор обязан увидеть до копии, а не в её паспорте после. Ловится
            // только отказ хранилища: сбой базы в реестре хранилищем не назван и уходит как есть.
            long? size;
            try { size = await blob.GetSizeAsync(path, BlobOwner.Any, ct); }
            catch (BlobStorageUnavailableException ex)
            {
                // Человеку — наш текст, причина (403, бакета нет, обрыв) — только здесь: отказ 409
                // в журнал не пишет никто, и без этой строки отличить ключ от лежащего порта нечем.
                logger.LogWarning(ex, "Оценка веса копии: хранилище отказало в размере объекта {BlobPath}", path);
                throw new BackupSizeUnknownException(ex);
            }
            // Отсутствующий блоб экспорт пропускает с предупреждением и записи в архиве не заводит -
            // оценка считает его так же, вместе с заголовком: до issue #1425 заголовок шёл за
            // каждый путь, и десять пропавших файлов завышали оценку на 3,6 КБ.
            if (size is null) missing.Add(path);
            else
            {
                blobBytes += size.Value;
                overhead += EntryOverhead($"blobs/{path}");
                // Файл, который назвали два модуля, у первого (BlobHolders.Add): в архиве он один.
                if (selection.Holders[path].Module is { } module)
                {
                    var (bytes, count) = byModule.GetValueOrDefault(module);
                    byModule[module] = (bytes + size.Value, count + 1);
                }
            }
        }

        // Паспорт копии (issue #831) - вторая JSON-запись архива. Считаем её тем же Deflate: без
        // неё оценка занижала бы вес на её размер, а сходство оценки с настоящим архивом
        // проверяется с точностью до сотен байт - то есть разъехалось бы сразу и молча. Считаем
        // ПОСЛЕ размеров файлов, как и копия пишет паспорт последним: о пропавших файлах тоже
        // говорит паспорт.
        WarnAboutScan(selection, missing, warnings);
        WarnAboutMissingBlobs(selection, missing, manifest, warnings);
        var summaryCounter = new CountingStream();
        await using (var deflate = new DeflateStream(summaryCounter, CompressionLevel.Fastest, leaveOpen: true))
            await deflate.WriteAsync(BackupFileStore.SummaryBytes(BuildSummary(manifest, paths.Count, warnings)), ct);
        manifestBytes += summaryCounter.Written;

        return new BackupSizeVariant(
            TotalBytes: manifestBytes + blobBytes + overhead,
            ManifestBytes: manifestBytes,
            BlobBytes: blobBytes,
            BlobCount: paths.Count,
            MissingBlobCount: missing.Count,
            Modules: ModuleWeights(byModule));
    }

    /// <summary>
    /// Доля файлов каждого модуля (work-05, ТЗ WORK-35) — все модули, чьи схемы снимает копия, и с
    /// нулём тоже. Состав «Настройка» данных модулей не несёт, и там у всех нули — это правда о копии.
    /// Чужого кода в <paramref name="byModule" /> не бывает: секции копии снимает тот же перечень модулей
    /// (<see cref="IModuleSchemaBackup.Modules" /> и <see cref="IModuleSchemaBackup.ReadAsync" />).
    /// </summary>
    private BackupModuleWeight[] ModuleWeights(Dictionary<string, (long Bytes, int Count)> byModule) =>
    [
        .. modules.Modules.Select(m =>
        {
            var (bytes, count) = byModule.GetValueOrDefault(m.Code);
            return new BackupModuleWeight(m.Code, m.Title, bytes, count);
        }),
    ];

    private async Task<BackupManifest> BuildManifestAsync(
        BackupScope scope, List<string> warnings, CancellationToken ct)
    {
        // Нереляционный провайдер (прогоны на памяти): ни транзакции, ни схем модулей там нет.
        if (!db.Database.IsRelational()) return await ReadManifestAsync(scope, warnings, ct);

        // Транзакция вызывающего: снимок уже открыт кем-то снаружи, и открывать второй нельзя —
        // но схемы модулей читаются в ЕЙ, а не мимо. Первая редакция здесь просто выходила раньше
        // времени, и копия, снятая внутри чужой транзакции, молча теряла бы данные модулей.
        //
        // ⚠️ Уровень изоляции при этом ПРОВЕРЯЕТСЯ (ревью PR #1108). На READ COMMITTED каждая команда
        // видит свой снимок, то есть копия собирается из разных моментов времени — ровно тот дефект,
        // ради которого копия открывает транзакцию вообще. Прежде здесь стояло обещание целостности
        // без проверки, и неверным оно было ещё до схем модулей: таблицы ядра читаются десятками
        // команд. Отказ дешевле копии, которая выглядит копией: у неё ссылки внутри могут не сходиться,
        // а узнается это при восстановлении — после аварии.
        if (db.Database.CurrentTransaction is { } outer)
        {
            var caller = outer.GetDbTransaction();
            if (caller.IsolationLevel is not (IsolationLevel.RepeatableRead or IsolationLevel.Serializable
                or IsolationLevel.Snapshot))
                throw new InvalidOperationException(
                    $"Копию просят снять внутри транзакции с уровнем изоляции {caller.IsolationLevel}. " +
                    "Целостного снимка на этом уровне не бывает: части копии окажутся из разных " +
                    $"моментов времени. Снимайте копию вне транзакции — тогда её откроет сама копия, " +
                    $"на {IsolationLevel.RepeatableRead}, — либо откройте свою на том же уровне.");

            return await WithModuleDataAsync(scope, warnings, caller, ct);
        }

        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var manifest = await WithModuleDataAsync(scope, warnings, tx.GetDbTransaction(), ct);
        await tx.CommitAsync(ct);
        return manifest;
    }

    /// <summary>
    /// Схемы модулей — в ТОЙ ЖЕ транзакции, что и таблицы ядра (issue #1073).
    ///
    /// <para>Это и есть причина, по которой у копии есть названное исключение из правила «нет общей
    /// транзакции ядро↔модуль»: прочитай мы схему модуля отдельным соединением, между двумя
    /// чтениями уместилась бы чужая запись — и в копии оказался бы счёт, ссылающийся на объект,
    /// которого в той же копии нет. Обнаружилось бы это при восстановлении, то есть после аварии.
    /// Подробности — в <see cref="IModuleSchemaBackup" />.</para>
    ///
    /// <para><b>Только в полной копии.</b> Модуль — про проектную работу (счета и накладные идут за
    /// стройкой), а конфигурационная копия остаётся ровно тем, чем была, и весит столько же.
    /// Различить внутри схемы модуля «настройку» и «проектное» копия не может: состав таблиц она
    /// спрашивает у базы, а не знает. Если у модуля появятся СВОИ настройки, которые нужны и в
    /// конфигурационной копии, разделять их придётся объявлением модуля — не догадкой копии.</para>
    /// </summary>
    private async Task<BackupManifest> WithModuleDataAsync(
        BackupScope scope, List<string> warnings, DbTransaction tx, CancellationToken ct)
    {
        var manifest = await ReadManifestAsync(scope, warnings, ct);
        if (scope != BackupScope.Full) return manifest;
        var omitted = new List<string>();
        var data = await modules.ReadAsync(tx, warnings, ct, omitted);
        return await WithFileOwnersAsync(manifest with
        {
            ModuleData = data,
            OmittedModules = omitted.Count > 0 ? [.. omitted] : null,
        }, ct);
    }
}
