using BHS.CRG.Application.Backup;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Objects;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Common;
using BHS.CRG.Domain.DataSets;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Schema;
using BHS.CRG.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;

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
    // Маркер хранится строкой без внешнего ключа. Проверяем итоговый набор источников,
    // включая пришедшие из копии, до фиксации транзакции. Старые оборванные ссылки пропускаем.
    private async Task CheckDataSetSourceTargetsAsync(IReadOnlyList<DocumentType> previous, CancellationToken ct)
    {
        var current = await db.DocumentTypes.Select(type => type.Id).ToHashSetAsync(ct);
        var removed = previous.Where(type => !current.Contains(type.Id)).ToDictionary(type => type.Id);
        if (removed.Count == 0) return;

        var removedIds = removed.Keys.ToArray();
        var materialized = await db.DataSetSources.Where(source => source.MaterializeTypeId.HasValue
                && removedIds.Contains(source.MaterializeTypeId.Value))
            .Select(source => source.MaterializeTypeId).FirstOrDefaultAsync(ct);
        if (materialized is { } target)
            throw new ConflictException(
                $"Тип «{removed[target].Name}» нельзя заменить определением из копии: его держит настройка материализации источника данных.");

        var markers = await db.DataSetSources
            .Where(source => source.File.Format == DataSetFormat.System
                && source.SheetOrPath.StartsWith(SystemDataSets.ObjectsMarkerPrefix))
            .Select(source => source.SheetOrPath).Distinct().ToListAsync(ct);
        foreach (var marker in markers)
            if (SystemDataSets.TryParseObjectsMarker(marker, out var id) && removed.TryGetValue(id, out var type))
                throw new ConflictException(
                    $"Справочник «{type.Name}» нельзя заменить определением из копии: его держит системный источник общих данных (public.dataset_sources.SheetOrPath).");
    }

    private async Task<IReadOnlyList<DocumentType>> ReplaceTypeNamesakesAsync(
        BackupDocumentType[] items, List<string> warnings, CancellationToken ct)
    {
        var copyIds = items.Select(i => i.Id).ToHashSet();
        var previous = await db.DocumentTypes.AsNoTracking().ToListAsync(ct);
        await RemoveUnoccupiedCatalogShellsAsync(previous, items, copyIds, warnings, ct);
        var here = await db.DocumentTypes.AsNoTracking()
            .Select(t => new { t.Id, t.Code, t.Name })
            .ToListAsync(ct);
        var snapshots = previous.ToDictionary(type => type.Id);

        foreach (var item in items)
        {
            // Сравнение — как у уникального индекса, по точному коду: отказывал именно он.
            var namesake = here.FirstOrDefault(t => t.Code == item.Code && t.Id != item.Id);
            // Здешний тип есть в копии под ДРУГИМ кодом — это переименование, а не тёзка: его строку
            // восстановление обновит само.
            if (namesake is null || copyIds.Contains(namesake.Id)) continue;
            if (!snapshots.TryGetValue(namesake.Id, out var snapshot)) throw TypeChangedDuringRestore(namesake.Name);

            await CatalogTypeReplacementLock.LockForRemovalAsync(db, namesake.Id, ct);
            var catalog = CoreRecordTypes.All.FirstOrDefault(spec => CoreCatalogProjectionHandler.Handles(spec)
                && string.Equals(spec.Code, snapshot.Code, StringComparison.OrdinalIgnoreCase));
            if (catalog is not null && !ModuleTypeProjectionHandler.IsInitialType(snapshot, catalog, previous))
                throw new ConflictException(
                    $"Справочник «{snapshot.Name}» нельзя заменить определением из копии: местная схема отличается от заводской.");
            await RemoveUnusedFactoryTemplateAsync(namesake.Id, ct);
            if (await HolderOfAsync(holders, namesake.Id, ct) is { } holder)
                throw new ConflictException(Occupied(item, holder));

            await RemoveUnchangedTypeAsync(snapshot, ct);
            warnings.Add($"Тип «{namesake.Name}» этой системы заменён одноимённым из копии (код {item.Code}): " +
                         "данных у здешнего не было.");
        }
        return previous;
    }

    private async Task PreserveCatalogRollbackAsync(IReadOnlyList<DocumentType> previous, BackupDocumentType[] items,
        List<string> warnings, CancellationToken ct)
    {
        if (items.Length == 0) return;
        var copyIds = items.Select(item => item.Id).ToHashSet();
        var merged = await db.DocumentTypes.AsNoTracking().ToListAsync(ct);
        var units = merged.FirstOrDefault(type => string.Equals(type.Code, CoreRecordTypes.UnitCode,
            StringComparison.OrdinalIgnoreCase));
        if (units is null) return;

        // Справочник единиц может прийти как из копии, так и с местной базы. Только после
        // объединения прежний проектор доходит до определения вида работы с другой стороны.
        var known = aftercare.PreviousCatalogRollbackConflicts(previous)
            .Concat(aftercare.PreviousCatalogRollbackConflicts(merged.Where(type => copyIds.Contains(type.Id)).ToArray()))
            .ToHashSet();
        var conflicts = NewConflicts(merged);
        if (conflicts.Length == 0) return;

        // Убрать можно только местное пустое заводское определение. Единицы из копии
        // нужны её данным, поэтому при конфликте сохраняем местную базу и отказываем в импорте.
        if (!copyIds.Contains(units.Id))
        {
            await RemoveUnoccupiedCatalogShellsAsync(merged, items, copyIds, warnings, ct, units.Id);
            conflicts = NewConflicts(await db.DocumentTypes.AsNoTracking().ToListAsync(ct));
        }
        if (conflicts is [var first, ..])
            throw new ConflictException(
                $"Копия несовместима с местными типами при откате проекции «{first.Code}». " +
                $"{first.Reason} Восстановите копию на отдельном экземпляре исходной версии до обновления.");

        (string Code, string Reason)[] NewConflicts(IReadOnlyList<DocumentType> types) =>
            aftercare.PreviousCatalogRollbackConflicts(types).Where(conflict => !known.Contains(conflict)).ToArray();
    }

    /// <summary>
    /// Свежее ядро уже ставит ссылки между системными справочниками. Перед заменой целей из копии
    /// разбираем эту цепь с листьев, но только для неизменённых заводских определений без держателей.
    /// </summary>
    private async Task RemoveUnoccupiedCatalogShellsAsync(
        IReadOnlyList<DocumentType> all, BackupDocumentType[] items, HashSet<Guid> copyIds,
        List<string> warnings, CancellationToken ct, Guid? obsoleteUnitId = null)
    {
        var byId = all.ToDictionary(type => type.Id);
        var catalogSpecs = CoreRecordTypes.All.Where(CoreCatalogProjectionHandler.Handles).ToArray();
        var importedCodes = items.Select(item => item.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var replaced = all.Where(type => importedCodes.Contains(type.Code) && !copyIds.Contains(type.Id))
            .Select(type => type.Id).ToHashSet();
        var role = items.Where(item => item.Schema.ValueKind == JsonValueKind.Object
            && item.Schema.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Array
            && tags.EnumerateArray().Any(tag => tag.ValueKind == JsonValueKind.String
                && TagCode.CodeOf(tag.GetString()) == FunctionalTag.RoleNomenclature)).Take(2).ToArray();

        var pristine = new Dictionary<Guid, (DocumentType Type, bool Catalog, HashSet<Guid> Targets)>();
        foreach (var spec in catalogSpecs.Concat(aftercare.ProjectedModuleTypes))
        {
            var factory = all.FirstOrDefault(type => type.Code == spec.Code && !copyIds.Contains(type.Id));
            if (factory is null || !ModuleTypeProjectionHandler.IsInitialType(factory, spec, all)) continue;
            var targets = DocumentTypeSchemaReader.EffectiveFields(factory.Id, byId)
                .Select(field => field.TypeId).OfType<Guid>().ToHashSet();
            pristine.Add(factory.Id, (factory, catalogSpecs.Contains(spec), targets));
        }

        var removed = new HashSet<Guid>();
        foreach (var (factory, catalog, targets) in pristine.Values)
            if (catalog && (factory.Id == obsoleteUnitId || replaced.Contains(factory.Id) || targets.Overlaps(replaced)
                || factory.Code == CoreRecordTypes.NomenclatureCode && role.Length == 1))
                removed.Add(factory.Id);
        // Модульный тип может держать заменяемый справочник даже в копии без этого модуля.
        while (pristine.Values.FirstOrDefault(entry => !removed.Contains(entry.Type.Id)
            && entry.Targets.Overlaps(removed)).Type is { } dependent)
            removed.Add(dependent.Id);

        if (role.Length == 1 && all.FirstOrDefault(type => !copyIds.Contains(type.Id)
            && !importedCodes.Contains(type.Code) && !removed.Contains(type.Id)
            && SchemaTags.SchemaHasTypeTag(type.Schema, FunctionalTag.RoleNomenclature)) is { } existing)
            throw new ConflictException(
                $"В копии и на этой системе разные справочники номенклатуры. " +
                $"Существующий тип «{existing.Code}» уже несёт эту роль.");

        // RestoreDocumentTypesAsync заменит схемы и родителей этих типов в той же транзакции.
        var restoredTypes = removed.Count == 0 ? [] : items
            .Where(item => Enum.TryParse<DocumentTypeKind>(item.Kind, out _)
                && item.Schema.ValueKind != JsonValueKind.Undefined)
            .ToArray();
        var restoredSchemas = restoredTypes.Select(item => JsonSerializer.Serialize(item.Schema)).ToArray();
        var restoredReferences = restoredTypes.SelectMany(item => TypeOwnershipRules.ReferencedTypeIds(item.Schema)).ToHashSet();
        var replacedSchemaIds = restoredTypes.Select(item => item.Id).ToArray();
        while (removed.Count > 0)
        {
            var leaf = removed.FirstOrDefault(id => !removed.Any(other => pristine[other].Targets.Contains(id)));
            if (leaf == Guid.Empty)
                throw new ConflictException("Заводские определения ссылаются друг на друга. Восстановление остановлено.");
            var factory = pristine[leaf].Type;
            await CatalogTypeReplacementLock.LockForRemovalAsync(db, factory.Id, ct);
            await RemoveUnusedFactoryTemplateAsync(factory.Id, ct);
            var leafText = leaf.ToString();
            var schemaRefersToLeaf = restoredReferences.Contains(leaf)
                || restoredSchemas.Any(schema => schema.Contains(leafText, StringComparison.OrdinalIgnoreCase));
            var holder = restoredTypes.Any(item => item.ParentId == leaf) ? "родитель типа из копии"
                : schemaRefersToLeaf ? "схема типа из копии" : null;
            if (holder is null)
            {
                // ParentId — внешний ключ. До удаления отсоединяем только подтипы, которые
                // импорт гарантированно обновит. При отказе вся транзакция вернёт их родителя.
                await db.DocumentTypes.Where(type => type.ParentId == leaf && replacedSchemaIds.Contains(type.Id))
                    .ExecuteUpdateAsync(setters => setters.SetProperty(type => type.ParentId, (Guid?)null), ct);
                holder = await HolderOfAsync(holders, factory.Id, ct, replacedSchemaIds);
            }
            if (holder is not null)
                throw new ConflictException(
                    $"Системный справочник «{factory.Name}» нельзя заменить определением из копии: его держит {holder}.");
            await RemoveUnchangedTypeAsync(factory, ct);
            removed.Remove(leaf);
            warnings.Add($"Пустое системное определение «{factory.Name}» уступило место справочникам из копии.");
        }
    }

    private async Task RemoveUnchangedTypeAsync(DocumentType snapshot, CancellationToken ct)
    {
        // Пока импорт проверял держателей, редактор мог сохранить расширение схемы.
        // Сверяем снимок в самом удалении, чтобы откатить весь импорт при такой правке.
        var removed = await db.DocumentTypes.Where(type => type.Id == snapshot.Id
            && type.Code == snapshot.Code && type.UpdatedAt == snapshot.UpdatedAt
            && type.ParentId == snapshot.ParentId && type.Schema == snapshot.Schema)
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
        Guid[]? replacedDocumentSchemas = null)
    {
        var held = await modules.FindAsync([id], ct);
        if (held.Any) return held.IsUnverified ? "проверить не удалось: " + held.Lines[0] : held.Lines[0];
        // Читаем после взятия замка. Текстовый поиск по UUID с дефисами пропускает
        // другие допустимые записи typeId, в том числе 32 цифры без разделителей.
        var remaining = db.DocumentTypes.AsNoTracking();
        if (replacedDocumentSchemas is { Length: > 0 })
            remaining = remaining.Where(type => !replacedDocumentSchemas.Contains(type.Id));
        await foreach (var schema in remaining.Select(type => type.Schema).AsAsyncEnumerable().WithCancellation(ct))
        {
            using var current = schema;
            if (TypeOwnershipRules.ReferencedTypeIds(current.RootElement).Contains(id))
                return "public.document_types.Schema";
        }
        return (await CoreHolderOfAsync([id], TypeIdColumn, history: [], ct, replacedDocumentSchemas))?.Address;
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
        Guid[]? replacedDocumentSchemas = null)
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
            var replacedRows = c is { Schema: "public", Table: "document_types", Column: "Schema" }
                ? replacedDocumentSchemas : null;
            if (!await MentionsAsync(target, column, patterns, ct, replacedRows)) continue;
            // Хоть один упомянут — уточняем, какой: путь отказа, его цена значения не имеет.
            foreach (var id in ids)
                if (await MentionsAsync(target, column, [Contains(id)], ct, replacedRows)) return (id, Address(c));
        }
        return null;

        static string Contains(Guid id) => "%" + id + "%";
        static string Address(HolderColumn c) => $"{c.Schema}.{c.Table}.{c.Column}";
    }

    private Task<bool> MentionsAsync(string target, string column, string[] patterns, CancellationToken ct,
        Guid[]? replacedRows)
    {
        var remainingRows = replacedRows is { Length: > 0 } ? " AND \"Id\" <> ALL({1})" : "";
        // Каждый массив передаётся параметром целиком.
        object[] parameters = remainingRows.Length == 0 ? [patterns] : [patterns, replacedRows!];
        return db.Database.SqlQueryRaw<bool>(
            $"SELECT EXISTS (SELECT 1 FROM {target} WHERE {column}::text ILIKE ANY({{0}}){remainingRows}) AS \"Value\"",
            parameters).SingleAsync(ct);
    }

    private static string Quoted(string name) => '"' + name.Replace("\"", "\"\"") + '"';

    private sealed record HolderColumn(string Schema, string Table, string Column, bool IsUuid);
}
