using BHS.CRG.Application.Backup;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Objects;
using BHS.CRG.Domain.Common;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Infrastructure.Backup;

/// <summary>
/// Тёзки типов при восстановлении — часть <see cref="BackupService" /> (issue #1400).
///
/// <para>Типы восстанавливаются по идентификатору. Но часть типов система заводит сама, при первом
/// старте: проекция типов модулей ставит «СтатьяВнеСтроек» под СВОИМ случайным идентификатором. Копия
/// системы с тем же модулем несёт тот же код под идентификатором исходной системы — для восстановления
/// это новый тип, вставка, и уникальный индекс по коду отказывал. Откатывалось всё восстановление:
/// переезд на новый сервер копией у системы со счетами не работал вовсе.</para>
///
/// <para><b>Правило.</b> Здешний тёзка, на которого ничто не ссылается, уступает место типу из копии:
/// копия — то, что переносят, а у тёзки нет ничего, что можно потерять. Тёзку, у которого есть данные,
/// восстановление не трогает и отказывает сразу, назвав тип и держателя: слить два разных типа под
/// одним кодом оно не умеет, а невнятный отказ базы о ключе ничего не говорит администратору.</para>
/// </summary>
public partial class BackupService
{
    private sealed record TypeNamesake(BackupDocumentType Copy, DocumentType Local);

    private sealed record TypeReplacementPlan(Dictionary<Guid, TypeNamesake> Namesakes, CatalogRestorePlan? Catalogs);

    private async Task<TypeReplacementPlan> LockImportedTypesAsync(
        BackupDocumentType[] items, CancellationToken ct)
    {
        var namesakes = await ReadTypeNamesakesAsync(items, ct);
        var catalogs = aftercare.RestoreCatalogDefinitions && items.Length > 0
            ? await PlanCatalogRestoreAsync(ct) : null;
        // Запись ссылок сначала блокирует типы, затем наборы, источники и карточки.
        // Смена уникального кода под тем же UUID тоже ждёт FOR KEY SHARE. Включаем все UUID копии:
        // тип с таким UUID мог появиться или сменить код после чтения тёзок.
        // Параллельные импорты берут замки в порядке ключей PostgreSQL, включая совпадения хешей.
        var ids = items.Select(item => item.Id).Concat(namesakes.Keys)
            .Concat(catalogs?.Factories.Keys.AsEnumerable() ?? []).Distinct().ToArray();
        var order = ids.Length < 2 ? ids : await db.Database.SqlQuery<Guid>($"""
            SELECT id AS "Value" FROM unnest({ids}) AS types(id)
            ORDER BY hashtext(CAST(id AS text)), id
            """).ToArrayAsync(ct);
        foreach (var id in order)
            await CatalogTypeReplacementLock.LockForRemovalAsync(db, id, ct);
        return new(namesakes, catalogs);
    }

    private static string? ImportedTypeError(BackupDocumentType[]? items)
    {
        if (items is null) return "В резервной копии отсутствует список типов.";

        var codes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (item is null || item.Code is null)
                return "В резервной копии есть пустое определение типа или тип без кода.";
            if (!codes.Add(item.Code))
                return $"В резервной копии повторяется код типа «{item.Code}».";
        }
        return null;
    }

    private async Task<Dictionary<Guid, TypeNamesake>> ReadTypeNamesakesAsync(
        BackupDocumentType[] items, CancellationToken ct)
    {
        if (items.Length == 0) return [];

        var copyIds = items.Select(i => i.Id).ToHashSet();
        var codes = items.Select(i => i.Code).Distinct().ToArray();
        // Тип с тем же UUID под другим кодом восстановление обновляет. Заменяем только точных тёзок.
        var here = await db.DocumentTypes.AsNoTracking()
            .Where(type => codes.Contains(type.Code) && !copyIds.Contains(type.Id))
            .ToDictionaryAsync(type => type.Code, ct);
        return items.Where(item => here.ContainsKey(item.Code))
            .Select(item => new TypeNamesake(item, here[item.Code])).ToDictionary(item => item.Local.Id);
    }

    private async Task ReplaceTypeNamesakesAsync(
        BackupDocumentType[] items, TypeReplacementPlan plan, CancellationToken ct)
    {
        var current = await ReadTypeNamesakesAsync(items, ct);
        var locked = plan.Namesakes;
        // Поздний тёзка требует нового прогона. Здесь импорт уже мог взять блокировки наборов и таблиц.
        foreach (var (id, namesake) in current)
            if (!locked.TryGetValue(id, out var saved) || saved.Copy.Id != namesake.Copy.Id)
                throw TypeChangedDuringRestore(namesake.Local.Name);
        foreach (var (id, namesake) in locked)
        {
            if (!current.TryGetValue(id, out var latest) || plan.Catalogs is not null
                && (latest.Local.UpdatedAt != namesake.Local.UpdatedAt || latest.Local.Group != namesake.Local.Group))
                throw TypeChangedDuringRestore(namesake.Local.Name);
            if (plan.Catalogs is { } catalogs && IsCatalogType(namesake.Local.Code)
                && !catalogs.Factories.ContainsKey(id))
                throw new ConflictException($"Справочник «{namesake.Local.Name}» нельзя заменить определением из копии: "
                    + "местная схема отличается от заводской.");
        }
        if (plan.Catalogs is { } catalogPlan)
            await RemoveUnoccupiedCatalogShellsAsync(catalogPlan, catalogPlan.Before, items, holders, ct);
        foreach (var (id, namesake) in locked)
        {
            if (plan.Catalogs?.Removed.ContainsKey(id) == true) continue;
            await RemoveUnusedFactoryTemplateAsync(id, ct);
            if (await HolderOfAsync(holders, id, ct) is { } holder)
                throw new ConflictException(Occupied(namesake.Copy, holder));
            await RemoveUnchangedTypeAsync(namesake.Local, ct);
        }
    }

    private async Task RemoveUnchangedTypeAsync(DocumentType snapshot, CancellationToken ct)
    {
        // Проверка держателей читает, но не блокирует метаданные самого определения.
        var removed = await db.DocumentTypes.Where(type => type.Id == snapshot.Id
            && type.Code == snapshot.Code && type.UpdatedAt == snapshot.UpdatedAt
            && type.Group == snapshot.Group && type.ParentId == snapshot.ParentId && type.Schema == snapshot.Schema)
            .ExecuteDeleteAsync(ct);
        if (removed == 0) throw TypeChangedDuringRestore(snapshot.Name);
    }

    private static ConflictException TypeChangedDuringRestore(string name) =>
        new($"Тип «{name}» изменился во время восстановления. Начните восстановление заново.");

    /// <summary>Чистая установка успевает завести форму. Пользовательские шаблоны и держатели остаются под защитой.</summary>
    private async Task RemoveUnusedFactoryTemplateAsync(Guid typeId, CancellationToken ct)
    {
        var templates = await db.Templates.AsNoTracking().Where(t => t.DocumentTypeId == typeId).Take(2).ToListAsync(ct);
        if (templates is not [var template] || !template.IsUntouchedFactoryDefault()) return;

        if (await CoreHolderOfAsync([template.Id], ("templates", "Id"), history: [], ct) is not null) return;

        // С тем же снимком: сохранение редактора между проверкой и удалением сохраняет держателя типа.
        // Удаление входит в транзакцию импорта и откатывается, если у типа найдётся другой держатель.
        await db.Templates.Where(t => t.Id == template.Id && t.DocumentTypeId == typeId
            && t.Name == template.Name && t.Content == template.Content && t.UpdatedAt == template.UpdatedAt
            && t.IsActive && t.IsDefault && t.Version == 1 && t.Parameters == null && t.Comment == null)
            .ExecuteDeleteAsync(ct);
    }

    private static string Occupied(BackupDocumentType item, string holder) =>
        $"Тип «{item.Name}» (код {item.Code}) есть и в копии, и на этой системе — под разными " +
        $"идентификаторами, и здешний уже занят: на него ссылается {holder}. Восстановление поверх " +
        "смешало бы два разных типа под одним кодом. Восстановите копию на пустую систему или смените " +
        "код здешнего типа в редакторе типов.";

    /// <summary>Собственная колонка типа: в ней идентификатор — сам тип, а не ссылка на него.</summary>
    private static readonly (string Table, string Column) TypeIdColumn = ("document_types", "Id");

    /// <summary>
    /// Кто держит здешний тип, — словами, или <c>null</c>.
    ///
    /// <para>Сначала порт держателей в модулях (<see cref="IRecordHolders" />), как у всякого удаления
    /// записи ядра: данные модулей — в том числе выключенного — он находит по схеме модулей и называет
    /// словами. Не ответил — удалять нельзя: «проверить не удалось» не значит «никто не держит».</para>
    /// </summary>
    private async Task<string?> HolderOfAsync(IRecordHolders modules, Guid id, CancellationToken ct,
        Guid[]? overwrittenSchemas = null)
    {
        var held = await modules.FindAsync([id], ct);
        if (held.Any) return held.IsUnverified ? "проверить не удалось: " + held.Lines[0] : held.Lines[0];
        // Строковый поиск UUID с дефисами пропускает другие допустимые написания typeId.
        var types = db.DocumentTypes.AsNoTracking();
        if (overwrittenSchemas is { Length: > 0 })
            types = types.Where(type => !overwrittenSchemas.Contains(type.Id));
        await foreach (var schema in types.Select(type => type.Schema)
            .AsAsyncEnumerable().WithCancellation(ct))
        {
            using var current = schema;
            if (TypeOwnershipRules.ReferencedTypeIds(current.RootElement).Contains(id)
                || overwrittenSchemas is not null
                    && current.RootElement.GetRawText().Contains(id.ToString(), StringComparison.OrdinalIgnoreCase))
                return "public.document_types.Schema";
        }
        return (await CoreHolderOfAsync([id], TypeIdColumn, history: [], ct,
            skipTypeSchemas: overwrittenSchemas is not null))?.Address;
    }

    /// <summary>
    /// Где в базе упомянут один из идентификаторов, — он сам и «схема.таблица.колонка» первого
    /// держателя, или <c>null</c>.
    ///
    /// <para>По схеме, а не по списку держателей: на тип ссылаются колонки ядра (объекты, шаблоны,
    /// планы комплектов, привязки) И таблицы модулей (счёт — своей колонкой), о которых ядро не знает
    /// ничего. Список, выписанный руками, пропустил бы держателя — и тип с данными был бы удалён.
    /// Тот же приём, что у сбора живых путей хранилища (<c>LiveBlobPathScan</c>): колонки-идентификаторы
    /// сравниваются точно, текст и JSON — по вхождению строки, без учёта регистра: GUID, записанный
    /// заглавными, — та же ссылка, и пропустить её значило бы оборвать её молча (ревью PR #1896).</para>
    ///
    /// <para><paramref name="own" /> — собственная колонка записи (<c>public</c>): строка самой записи
    /// держателем не считается. <paramref name="history" /> — таблицы <c>public</c>, где упоминание —
    /// история, а не ссылка (у профилей — журнал, задачи, уведомления; у типов — ни одной).</para>
    ///
    /// <para>Цена — проход по таблицам целиком, ОДИН на все спрошенные идентификаторы: запрос на
    /// колонку отвечает «есть ли хоть один», и только найденный уточняется. Платится лишь при тёзке, то
    /// есть на чужой для копии системе.</para>
    /// </summary>
    private async Task<(Guid Id, string Address)?> CoreHolderOfAsync(
        IReadOnlyList<Guid> ids, (string Table, string Column) own, string[] history, CancellationToken ct,
        bool skipTypeSchemas = false)
    {
        if (ids.Count == 0) return null;
        var (ownTable, ownColumn) = own;
        var columns = await db.Database.SqlQuery<HolderColumn>($"""
            SELECT table_schema AS "Schema", table_name AS "Table", column_name AS "Column",
                   data_type = 'uuid' AS "IsUuid"
            FROM information_schema.columns c
            WHERE table_schema NOT IN ('pg_catalog', 'information_schema')
              AND data_type IN ('uuid', 'jsonb', 'json', 'text', 'character varying', 'ARRAY')
              AND NOT (table_schema = 'public' AND table_name = {ownTable} AND column_name = {ownColumn})
              AND NOT (table_schema = 'public' AND table_name = ANY({history}))
              AND NOT ({skipTypeSchemas} AND table_schema = 'public' AND table_name = 'document_types' AND column_name = 'Schema')
              AND EXISTS (SELECT 1 FROM information_schema.tables t
                          WHERE t.table_schema = c.table_schema AND t.table_name = c.table_name
                            AND t.table_type = 'BASE TABLE')
            ORDER BY 1, 2, 3
            """).ToListAsync(ct);

        var idArray = ids.ToArray();
        var patterns = ids.Select(Contains).ToArray();
        foreach (var c in columns)
        {
            var target = $"{Quoted(c.Schema)}.{Quoted(c.Table)}";
            var column = Quoted(c.Column);
            if (c.IsUuid)
            {
                var hit = await db.Database.SqlQueryRaw<Guid>(
                    $"SELECT {column} AS \"Value\" FROM {target} WHERE {column} = ANY({{0}}) LIMIT 1", (object)idArray)
                    .ToListAsync(ct);
                if (hit.Count > 0) return (hit[0], Address(c));
                continue;
            }
            if (!await MentionsAsync(target, column, patterns, ct)) continue;
            // Хоть один упомянут — уточняем, какой: путь отказа, его цена значения не имеет.
            foreach (var id in ids)
                if (await MentionsAsync(target, column, [Contains(id)], ct)) return (id, Address(c));
        }
        return null;

        static string Contains(Guid id) => "%" + id + "%";
        static string Address(HolderColumn c) => $"{c.Schema}.{c.Table}.{c.Column}";
    }

    private Task<bool> MentionsAsync(string target, string column, string[] patterns, CancellationToken ct) =>
        db.Database.SqlQueryRaw<bool>(
            $"SELECT EXISTS (SELECT 1 FROM {target} WHERE {column}::text ILIKE ANY({{0}})) AS \"Value\"",
            // string[] — сам по себе params object[]: без приведения массив разошёлся бы на параметры.
            (object)patterns)
            .SingleAsync(ct);

    private static string Quoted(string name) => '"' + name.Replace("\"", "\"\"") + '"';

    private sealed record HolderColumn(string Schema, string Table, string Column, bool IsUuid);
}
