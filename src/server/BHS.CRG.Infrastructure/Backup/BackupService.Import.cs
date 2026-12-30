using Microsoft.Extensions.Logging;
using System.IO.Compression;
using System.Text.Json;
using BHS.CRG.Application.Activity;
using BHS.CRG.Application.Backup;
using BHS.CRG.Application.Documents;
using BHS.CRG.Domain.Common;
using BHS.CRG.Domain.Storage;
using BHS.CRG.Infrastructure.Onec;
using BHS.CRG.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace BHS.CRG.Infrastructure.Backup;

/// <summary>
/// Применение копии: оркестровка восстановления — часть <see cref="BackupService" />.
///
/// <para>Здесь только порядок и отчёт; сами таблицы восстанавливают методы в
/// <c>BackupService.Restore.cs</c>. Выделено из файла в 1790 строк (issue #1021): это операция с
/// наибольшей ценой ошибки — она пишет поверх живых данных, — и читать её вперемешку с выгрузкой
/// было нельзя.</para>
/// </summary>
public partial class BackupService
{
    public async Task<RestoreReport> ImportAsync(Stream zipStream, CancellationToken ct = default,
        long? continueAtVersion = null)
    {
        using var zip = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true);

        var manifestEntry = zip.GetEntry("manifest.json")
            ?? throw new ConflictException("Файл не является резервной копией BHS.CRG (отсутствует manifest.json).");

        BackupManifest manifest;
        // Читаем прямо из записи архива, без промежуточного MemoryStream: манифест несёт картинки
        // в base64, на рабочей системе это сотни мегабайт, и лишняя копия целиком в куче больших
        // объектов ничего не давала — разбор и так идёт вперёд по потоку (issue #831).
        await using (var es = manifestEntry.Open())
            manifest = await JsonSerializer.DeserializeAsync<BackupManifest>(es, JsonOptions, ct)
                       ?? throw new ConflictException("Не удалось прочитать manifest.json.");

        string? conversionNotice = null;
        var warnings = new List<string>();
        const string restoreErrorPrefix = "Ошибка восстановления БД: ";

        if (manifest.SchemaVersion > CurrentSchemaVersion)
            warnings.Add($"Резервная копия создана в более новой версии системы (schema v{manifest.SchemaVersion}). Часть данных могла быть пропущена.");
        else if (manifest.SchemaVersion < CurrentSchemaVersion)
            throw new ConflictException(
                $"Резервная копия создана в старом формате (schema v{manifest.SchemaVersion}) и несовместима с текущей версией " +
                $"после унификации объектов (issue #84). Восстановление такой копии невозможно.");

        var activity = PlanOfferAuditMaintenance.FromBackup(manifest.ActivityLog ?? []);
        await PlanOfferAuditMaintenance.ValidateLocalAsync(db, ct);

        var onec = manifest.IncludesProjectData == true ? manifest.OnecNomenclature : null;
        var legacyOnec = onec is { Matches: null } ? onec : null;
        var lockManagedEnums = ImportsManagedEnums(manifest);
        await using var earlyTransaction = continueAtVersion.HasValue || legacyOnec is not null || lockManagedEnums
            ? await db.Database.BeginTransactionAsync(ct) : null;
        // Версию проверяем под замком экземпляра до работы с типами и сохраняем снимок до commit.
        var continuationTarget = continueAtVersion is { } version ? await _identity.LockAsync(version, ct) : null;
        var plan = continuationTarget is not null ? ValidateContinuation(manifest, continuationTarget) : null;
        if (plan is { ChangesInstance: true })
            await EnsureEmptyContinuationTargetAsync(lockTables: false, ct);

        var typeError = ImportedTypeError(manifest.DocumentTypes);
        TypeReplacementPlan? replacedTypes = null;
        try
        {
            // Для применимой копии замки типов предшествуют блокировке таблиц продолжения.
            if (earlyTransaction is not null && typeError is null)
                replacedTypes = await LockImportedTypesAsync(manifest.DocumentTypes, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            warnings.Insert(0, restoreErrorPrefix + ex.Message);
            return new RestoreReport(false, conversionNotice, warnings, 0, 0, 0, 0, 0, 0, 0, 0);
        }
        if (plan is { ChangesInstance: true })
            await EnsureEmptyContinuationTargetAsync(lockTables: true, ct);

        if (typeError is not null)
        {
            warnings.Insert(0, restoreErrorPrefix + typeError);
            return new RestoreReport(false, conversionNotice, warnings, 0, 0, 0, 0, 0, 0, 0, 0);
        }
        var source = plan?.Source;
        if (source is null && manifest.IncludesProjectData == true && (manifest.InstanceId is null || manifest.InstanceId == Guid.Empty))
            warnings.Add("В полной копии нет UUID источника. Прежние полевые подключения из неё продолжить нельзя.");

        OnecMatch[]? legacyMatches = null;
        if (legacyOnec is not null)
        {
            // Отказ для старой секции проверяем до любых записей в хранилище. Слот
            // остаётся заблокирован до применения секции, поэтому связи не изменятся.
            try
            {
                await OnecRefreshState.LockSettingsAsync(db, ct);
                legacyMatches = await PreserveLegacyOnecMatchesAsync(legacyOnec, ct);
            }
            catch (ConflictException ex)
            {
                warnings.Insert(0, restoreErrorPrefix + ex.Message);
                return new RestoreReport(false, conversionNotice, warnings, 0, 0, 0, 0, 0, 0, 0, 0);
            }
        }

        // Подмена защищённого определения должна остановить импорт до записи файлов.
        // В транзакции ниже политика повторно проверяется вместе с локальными данными.
        try
        {
            if (lockManagedEnums)
            {
                // Сохраняем порядок OneC → перечисления → классификаторы. Отсюда до commit
                // правка перечня не может изменить результат проверки перед записью файлов.
                if (onec is not null && legacyOnec is null)
                    await OnecRefreshState.LockSettingsAsync(db, ct);
                await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({AdvisoryLockKeys.ManagedEnumValues})", ct);
            }
            await ValidateManifestFieldTypesAsync(manifest, ct);
            foreach (var definition in manifest.DocumentTypes)
                TypstRenderSchema.EnsureValid(definition.Schema, definition.Name);
        }
        catch (ConflictException ex)
        {
            warnings.Insert(0, restoreErrorPrefix + ex.Message);
            return new RestoreReport(false, conversionNotice, warnings, 0, 0, 0, 0, 0, 0, 0, 0);
        }

        // Файлы должны существовать к моменту появления ссылок на них в БД.
        var blobEntries = zip.Entries.Where(e => e.FullName.StartsWith("blobs/", StringComparison.OrdinalIgnoreCase)).ToList();
        // Всё, что лежит в архиве, — положенное и то, что положить не удалось: о втором отчёт говорит
        // ниже сам, и проверки файлов не должны звать его «в копии нет».
        var archived = blobEntries.Select(e => e.FullName["blobs/".Length..]).ToHashSet(StringComparer.Ordinal);
        if (source is not null && SelectBlobs(manifest, warnings).Paths.Any(path => !archived.Contains(path)))
            throw new ConflictException("Продолжение экземпляра требует полной копии со всеми её файлами.");
        // Положенное на самом деле: скан, который в архиве был, но записать его не удалось, — всё равно
        // документ без сертификата, и сказать об этом нужно словами документа (ревью PR #1440).
        var restored = new HashSet<string>(StringComparer.Ordinal);
        // Секция задаёт владельца по умолчанию. Если файл принадлежал другому владельцу, копия
        // хранит владельца из реестра, действовавшего при экспорте (ТЗ CORE-37.2).
        var owners = FileOwners(manifest);
        foreach (var (path, owner) in manifest.FileOwnerOverrides ?? [])
            if (owners.ContainsKey(path)) owners[path] = owner;
        int blobsRestored = 0;
        foreach (var entry in blobEntries)
        {
            var blobPath = entry.FullName["blobs/".Length..];
            if (string.IsNullOrEmpty(blobPath)) continue;
            try
            {
                var contentType = GetContentTypeFromExtension(Path.GetExtension(blobPath));
                using var entryMs = new MemoryStream();
                await using (var es = entry.Open())
                    await es.CopyToAsync(entryMs, ct);
                entryMs.Position = 0;
                await blob.PutAsync(
                    blobPath, entryMs, contentType, owners.GetValueOrDefault(blobPath, BlobOwner.Core), ct);
                restored.Add(blobPath);
                blobsRestored++;
            }
            catch (Exception ex) when (source is null)
            {
                warnings.Add($"Не удалось восстановить файл «{blobPath}»: {ex.Message}");
            }
        }

        if (blobEntries.Count > 0)
            warnings.Insert(0, $"Файлы: восстановлено {blobsRestored} из {blobEntries.Count}.");


        var stats = new RestoreStats();
        BackupModuleSchema[] restoredModules = [];
        await using var ordinaryImport = earlyTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        var tx = earlyTransaction ?? ordinaryImport!;
        try
        {
            replacedTypes ??= await LockImportedTypesAsync(manifest.DocumentTypes, ct);
            if (onec is not null && legacyOnec is null && !lockManagedEnums)
                await OnecRefreshState.LockSettingsAsync(db, ct);
            var workTypeGroups = manifest.IncludesProjectData == true ? manifest.WorkTypeGroups : null;
            await LockWorkTypeGroupsAsync(ct);
            var nomenclatureGroups = manifest.IncludesProjectData == true ? manifest.NomenclatureGroups : null;
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_xact_lock({AdvisoryLockKeys.NomenclatureGroups})", ct);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_xact_lock({AdvisoryLockKeys.CustomClassificationTrees})", ct);
            await RestorePrimitiveTypesAsync(manifest.PrimitiveTypes ?? [], stats, ct);
            var treeCodes = await RestoreEnumTypesAsync(manifest.EnumTypes ?? [], stats, ct);
            manifest = UseLocalClassificationCodes(manifest, treeCodes);
            // Тёзки профилей — до самих профилей (issue #1570): встроенный профиль новая система
            // завела под своим идентификатором, и вставка правленного из копии упала бы на коде.
            await ReplaceProfileNamesakesAsync(
                manifest.RecognitionProfiles ?? [], manifest.DataSetFiles ?? [], warnings, ct);
            await RestoreRecognitionProfilesAsync(manifest.RecognitionProfiles ?? [], stats, warnings, ct);
            await ValidateClassificationImportAsync(manifest, ct);
            // Тёзки — до типов (issue #1400): тип, который новая система завела сама, стоит под своим
            // идентификатором, и вставка одноимённого из копии упала бы на уникальности кода.
            // Снимок удалённой старой версией связи не удерживает тёзку типа.
            await MaterialLinkHistory.RemoveOrphansAsync(db, ct);
            await ReplaceTypeNamesakesAsync(manifest.DocumentTypes, replacedTypes, ct);
            await RestoreDocumentTypesAsync(manifest.DocumentTypes, stats, warnings, ct);
            await AssignDirectoryRolesAsync(manifest, warnings, ct);
            if (replacedTypes.Catalogs is { } catalogs)
                await PreserveCatalogRollbackAsync(catalogs, manifest.DocumentTypes, ct);
            await RestoreTemplatesAsync(manifest.Templates, stats, warnings, ct);
            await RestoreTemplateAssetsAsync(manifest.TemplateAssets ?? [], stats, warnings, ct);
            await RestoreTypstUserLibAsync(manifest.TypstUserLib, stats, ct);
            await RestoreTypstUserLibFilesAsync(manifest.TypstUserLibFiles, stats, ct);
            await RestoreCatalogEntitiesAsync(manifest.CatalogEntities, stats, warnings, ct);
            // Носители областей — ДО общих данных и документов качества (issue #833). Порядок тут
            // не вкусовой: запись уровня стройки восстановиться не может, пока стройки нет, и
            // прежде она молча пропускалась с предупреждением «относится к стройке, которой нет».
            // Предупреждение исчезает само, когда носители в копии есть; у старой копии их нет —
            // и поведение остаётся прежним.
            await RestoreConstructionsAsync(manifest.Constructions ?? [], stats, ct);
            await RestoreSectionsAsync(manifest.Sections ?? [], stats, warnings, ct);
            await RestoreDocumentSetsAsync(manifest.DocumentSets ?? [], stats, warnings, ct);
            // План — после комплектов (носитель) и после типов документов (на них ссылается).
            await RestoreDocumentSetPlansAsync(manifest.DocumentSetPlans ?? [], stats, warnings, ct);
            await RestoreCommonDataEntriesAsync(
                manifest.CommonDataEntries, manifest.KnowsRecordArchive == true, stats, warnings, ct);
            // Перечень работ — ПОСЛЕ общих данных: позиция ссылается на запись классификатора
            // и на единицу измерения, а это объекты общего типа. До них перечень уехал бы
            // в сироты целиком, с предупреждением «нет вида работы или единицы».
            // «Данные модулей в копии есть» считается по СТРОКАМ, а не по числу секций (ревью
            // PR #1108): у модуля costs сегодня ноль таблиц, но секция всё равно есть — и оговорка про
            // оборванные ссылки модуля выдавалась бы при любом сопоставлении позиции по ключу. Человек
            // пошёл бы искать то, чего нет, а тревога, звучащая без повода, перестаёт значить что-либо.
            var moduleRowsInCopy =
                manifest.ModuleData?.Any(m => m.Tables.Any(t => t.Rows.Length > 0)) == true;
            await RestoreWorkPlanItemsAsync(
                manifest.WorkPlanItems ?? [], moduleRowsInCopy, stats, warnings, ct);
            // Документы комплектов — после типов (тип документа) и после комплектов (носитель).
            await RestoreDocumentsAsync(manifest.Documents ?? [], stats, warnings, ct);
            // Документ мог приехать под идентификатором архивной записи: фасета добавилась, а
            // колонку архива сохранение не пишет. Документ в архиве не бывает (issue #1185).
            await archive.ClearOnDocumentsAsync(ct);
            // После типов документов: шаблон маппинга висит на типе и без него бессмыслен.
            await RestoreDataSetBindingTemplatesAsync(manifest.DataSetBindingTemplates ?? [], stats, warnings, ct);
            // Зависимостей нет вовсе — место в порядке произвольно.
            await RestoreReconciliationAliasesAsync(manifest.ReconciliationAliases ?? [], stats, warnings, ct);
            await RestoreDataSetProcessingTemplatesAsync(manifest.DataSetProcessingTemplates ?? [], stats, ct);
            // После типов документов: подтип сертификата — обычный тип, и без него документ качества
            // не показать.
            await RestoreQualityDocumentsAsync(
                manifest.QualityDocuments ?? [],
                manifest.IncludesProjectData == true, stats, warnings, ct);
            // Наборы данных: файл → источники → привязки. Привязка адресует и источник, и объект-
            // владельца, поэтому идёт последней из трёх и после документов с общими данными.
            await RestoreDataSetFilesAsync(manifest.DataSetFiles ?? [], stats, warnings, ct);
            var copiedSources = await RestoreDataSetSourcesAsync(manifest.DataSetSources ?? [], stats, warnings, ct);
            await CheckDataSetSourceTargetsAsync(replacedTypes, copiedSources, ct);
            await RestoreDataSetBindingsAsync(manifest.DataSetBindings ?? [], stats, warnings, ct);
            // Определение сверки адресует источники по идентификатору — только после них.
            await RestoreReconciliationsAsync(manifest.Reconciliations ?? [], stats, warnings, ct);
            // Связка «материал ↔ документ качества» — после самих документов качества.
            await RestoreMaterialQualityLinksAsync(manifest, stats, warnings, ct);
            await RestoreAppSettingsAsync(manifest.AppSettings ?? [], manifest.ModuleData ?? [], stats, warnings, ct);
            await RestoreTableViewsAsync(manifest.TableViews ?? [], stats, warnings, ct);
            await RestorePrintProfilesAsync(manifest.PrintProfiles ?? [], stats, warnings, ct);
            var cleanedOfferAudit = await PlanOfferAuditMaintenance.DuringRestoreAsync(db, ct);
            await RestoreActivityLogAsync(activity, stats, ct);
            await RestorePeriodClosuresAsync(manifest.PeriodClosures ?? [], stats, warnings, ct);
            if (onec is not null)
                await RestoreOnecNomenclatureAsync(onec, legacyMatches, stats, ct);
            if (workTypeGroups is not null) await RestoreWorkTypeGroupsAsync(workTypeGroups, stats, warnings, ct);
            if (nomenclatureGroups is not null) await RestoreNomenclatureGroupsAsync(nomenclatureGroups, stats, warnings, ct);
            await ValidateClassificationGraphAsync(ct);
            if (plan is { ChangesInstance: true }) RequireRestoredProjects(manifest, stats);
            // Схемы модулей — ПОСЛЕДНИМИ и в ЭТОЙ ЖЕ транзакции (issue #1073). Последними потому,
            // что строка модуля адресует объект ядра идентификатором: до объектов ей ссылаться не на
            // что. В той же транзакции потому, что отказ на данных модуля обязан откатить
            // восстановление целиком — иначе у заказчика остаётся ядро из копии и счета прежние, а
            // отличить это от исправного восстановления нечем (см. IModuleSchemaBackup).
            //
            // null — копия снята версией до A2b, схем модулей она не знала (или копия
            // конфигурационная); пустой массив — знала, а модулей со схемой на том экземпляре не было.
            // Первое молчит. Второе восстановление модулей называет само: данных включённого здесь
            // модуля в копии нет, а на этом экземпляре они есть (issue #1158).
            if (manifest.ModuleData is not null)
            {
                var moduleData = NormalizeDeviceIdentity(manifest);
                var outcome = await modules.RestoreAsync(moduleData, tx.GetDbTransaction(), warnings, ct);
                foreach (var section in outcome.Stats)
                    stats.Count(section.Label, section.Created, section.Updated);
                restoredModules = outcome.Restored;
                if (source is not null && moduleData.Any(section => section.Tables.Any(table =>
                        table.Rows.Length > 0 && !restoredModules.Any(restoredSection =>
                            restoredSection.Module == section.Module &&
                            restoredSection.Tables.Any(restoredTable => restoredTable.Table == table.Table)))))
                    throw new ConflictException("Некоторые данные модулей из полной копии не восстановлены.");
            }
            var cleanup = await WorkContentMaintenance.DuringRestoreAsync(db, ct);
            if (source is { } next && continuationTarget is not null)
                await _identity.ChangeAsync(continuationTarget, next, ActivityActions.InstanceContinued, ct);
            await tx.CommitAsync(ct);
            cleanup.Log(logger);
            if (cleanedOfferAudit != 0)
                logger.LogInformation("Аудит КП Plan при восстановлении: обновлено {Count} записей", cleanedOfferAudit);
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync(CancellationToken.None);
            warnings.Insert(0, restoreErrorPrefix + ex.Message);
            // Записи объектов в хранилище не участвуют в транзакции БД. Удалять
            // их при откате нельзя: путь мог совпасть с уже существующим файлом.
            if (blobsRestored > 0)
                warnings.Insert(1,
                    $"В хранилище остались {blobsRestored} файлов из копии: откат БД не отменяет запись в хранилище. " +
                    "Повторное восстановление перезапишет их " +
                    "теми же данными — удалять вручную не требуется.");
            return new RestoreReport(false, conversionNotice, warnings, 0, 0, 0, 0, 0, 0, 0, 0);
        }

        // База зафиксирована: дальше только слова отчёта. Вне try нарочно — отказ или отмена здесь
        // не «ошибка восстановления», и откат уже зафиксированной транзакции бросил бы сам, превратив
        // восстановленную базу в отказ запроса без отчёта.
        if (replacedTypes.Catalogs is { } projectedCatalogs)
            foreach (var type in projectedCatalogs.Removed.Values)
                warnings.Add($"Пустое системное определение «{type.Name}» уступило место справочникам из копии.");
        foreach (var namesake in replacedTypes.Namesakes.Values)
            warnings.Add($"Тип «{namesake.Local.Name}» этой системы заменён одноимённым из копии (код {namesake.Copy.Code}): " +
                         "данных у здешнего не было.");
        await WarnAboutMissingFilesAsync(manifest, archived, restored, warnings, ct);
        await WarnAboutModuleFilesAsync(restoredModules, archived, warnings, ct);
        // То, что старт делает после миграций, — и восстановлению (issue #1400): роль справочника
        // назначена только что, и тип модуля, который на неё опирается, иначе появился бы лишь
        // после перезапуска.
        await aftercare.RunAsync(warnings, ct);

        return new RestoreReport(true, conversionNotice, warnings,
            stats.DocumentTypesCreated, stats.DocumentTypesUpdated,
            stats.TemplatesCreated, stats.TemplatesUpdated,
            stats.CatalogEntitiesCreated, stats.CatalogEntitiesUpdated,
            stats.CommonDataEntriesCreated, stats.CommonDataEntriesUpdated,
            stats.PrimitiveTypesCreated, stats.PrimitiveTypesUpdated,
            stats.EnumTypesCreated, stats.EnumTypesUpdated,
            stats.TemplateAssetsCreated, stats.TemplateAssetsUpdated,
            stats.TypstUserLibRestored,
            stats.TypstUserLibFilesRestored,
            stats.RecognitionProfilesCreated, stats.RecognitionProfilesUpdated,
            stats.DataSetBindingTemplatesCreated, stats.DataSetBindingTemplatesUpdated,
            stats.ReconciliationAliasesCreated, stats.ReconciliationAliasesUpdated,
            stats.DataSetProcessingTemplatesCreated, stats.DataSetProcessingTemplatesUpdated,
            stats.QualityDocumentsCreated, stats.QualityDocumentsUpdated,
            stats.ProjectSections());
    }

    // ── Ссылки на документы ───────────────────────────────────────────────────

    /// <summary>
    /// Идентификаторы ДОКУМЕНТОВ, на которые ссылается запись общих данных.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Документы в копию не входят осознанно. Но запись общих данных может нести <c>_baseRef</c> на
    /// документ (наследование реквизитов, issue #71) или <c>$ref</c> вида «document»/«instance»
    /// внутри реквизитов.
    /// </para>
    /// <para>
    /// Оборванная ссылка ничего не ломает сразу: при генерации резолвер просто вернёт собственные
    /// данные объекта — без ошибки, без предупреждения и без унаследованных полей. То есть дефект
    /// проявится далеко от восстановления, в неверном PDF, и связать одно с другим будет уже нечем.
    /// Поэтому собираем адреса и проверяем их наличие в БД.
    /// </para>
    /// <para>
    /// Читаем строки ТОЛЬКО убедившись, что это строки: <c>Data</c> — произвольный пользовательский
    /// JSON, и поле с именем <c>$ref</c> или <c>_baseRef.kind</c> нестрокового вида уронило бы
    /// <c>GetString()</c>, а с ним и всё восстановление. Так же осторожничают и остальные читатели
    /// ссылок в коде.
    /// </para>
    /// </remarks>

    /// <summary>
    /// Файлы модулей после удавшегося восстановления (issue #1261).
    ///
    /// <para>Отказ самой проверки восстановление не роняет и за откат не выдаётся: база уже
    /// зафиксирована, и «ошибка восстановления» была бы неправдой. Отчёт говорит, что проверить не
    /// удалось, — молчание читалось бы как «файлы на месте».</para>
    /// </summary>
    private async Task WarnAboutModuleFilesAsync(
        BackupModuleSchema[] restored, HashSet<string> archived, List<string> warnings, CancellationToken ct)
    {
        if (restored.Length == 0) return;

        try
        {
            await modules.WarnAboutMissingFilesAsync(restored, archived, warnings, ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Не удалось проверить файлы модулей после восстановления");
            warnings.Add(
                "Данные восстановлены, но проверить, на месте ли файлы модулей (файлы счетов), не " +
                $"удалось: {CheckFailure(ex)}. Откройте файл у нескольких счетов из копии.");
        }
    }

    /// <summary>
    /// Владелец по секции модуля, используемый прежними копиями и файлами без переопределения.
    /// </summary>
    private static Dictionary<string, string> FileOwners(BackupManifest manifest)
    {
        var owners = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var section in manifest.ModuleData ?? [])
            foreach (var path in section.Files ?? [])
                owners.TryAdd(path, section.Module);
        return owners;
    }
}
