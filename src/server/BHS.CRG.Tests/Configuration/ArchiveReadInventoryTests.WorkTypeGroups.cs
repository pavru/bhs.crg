namespace BHS.CRG.Tests.Configuration;

public partial class ArchiveReadInventoryTests
{
    private static readonly Dictionary<string, Row> Reads = CoreAndModuleReads().Concat(WorkTypeGroupReads())
        .Concat(QualityDocumentReads())
        .ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);

    private static Dictionary<string, Row> WorkTypeGroupReads() => new(StringComparer.Ordinal)
    {
        ["BHS.CRG.Api/Modules/Ports/ModuleCatalogReferenceGuard.cs|held = await records.ReadForUpdateAsync(ids, ct);"] =
            Service("чтение под блокировкой для проверки, что модуль не записывает новые ссылки на архивные карточки"),
        ["BHS.CRG.Api/Endpoints/Core/WorkTypeGroupEndpoints.cs|join card in db.DomainObjects on membership.WorkTypeId equals card.Id"] =
            Seen("выдаёт только связи для показа групп существующих карточек, включая архивные записи каталога"),
        ["BHS.CRG.Api/Endpoints/Core/WorkTypeGroupEndpoints.cs|join workType in db.DomainObjects on membership.WorkTypeId equals workType.Id"] =
            Seen("подбирает назначения при архивировании группы: архивные виды работ блокируют операцию, связи вышедших из семьи можно снять"),
        ["BHS.CRG.Api/Endpoints/Core/WorkTypeGroupEndpoints.cs|.Where(x => x.WorkTypeId == id && db.DomainObjects.Any(card => card.Id == id && card.Facet == null))"] =
            Seen("читает сохранённый набор назначений и его версию, в том числе для архивной карточки или записи вне семейства"),
        ["BHS.CRG.Api/Endpoints/Core/WorkTypeGroupEndpoints.cs|await using var locked = await objects.ReadForUpdateAsync([id], ct);"] =
            Service("чтение под блокировкой: архивный вид сохраняет набор до возврата из архива, прежние назначения записей вне семьи можно снять"),
        ["BHS.CRG.Infrastructure/Backup/BackupService.WorkTypeGroups.cs|var validRecords = db.DomainObjects.Where(x => x.Facet == null && typeIds.Contains(x.CompositeTypeId)).Select(x => x.Id);"] =
            Service("сохраняет назначения видов работ вместе с архивными карточками справочника"),
        ["BHS.CRG.Infrastructure/Backup/BackupService.WorkTypeGroups.cs|var cards = await db.DomainObjects.Where(x => incomingSets.Contains(x.Id))"] =
            Service("проверяет цели восстанавливаемых назначений, включая архивные карточки"),
        ["BHS.CRG.Api/Endpoints/Core/NomenclatureGroupEndpoints.cs|.Join(db.DomainObjects, m => m.PositionId, card => card.Id,"] =
            Seen("при отказе архива группы показывает всех держателей, включая архивные позиции"),
        ["BHS.CRG.Api/Endpoints/Core/NomenclatureGroupEndpoints.cs|await using var locked = await objects.ReadForUpdateAsync([id], ct);"] =
            Service("чтение под блокировкой: новые назначения требуют действующей позиции, сохранённые можно снять"),
        ["BHS.CRG.Api/Endpoints/Core/NomenclatureGroupEndpoints.cs|var query = db.DomainObjects.AsNoTracking().Where(x => x.ScopeLevel == CatalogScope.System && x.ScopeId == null"] =
            Service("база чтения системных карточек; выбор и показ различает обязательный RecordsFor"),
        ["BHS.CRG.Infrastructure/Backup/BackupService.NomenclatureGroups.cs|var validPositions = await db.DomainObjects.CountAsync(card =>"] =
            Service("проверяет существование сохраняемых карточек при восстановлении, включая архивные и вышедшие из семейства"),
        ["BHS.CRG.Api/Endpoints/Catalog/ClassificationTreeEnumEndpoints.cs|return await db.DomainObjects.AnyAsync(group => group.CompositeTypeId == ClassificationTrees.GroupTypeId"] =
            Service("защищает коды от удаления, пока есть действующие или архивные группы"),
        ["BHS.CRG.Api/Endpoints/Catalog/EnumTypeEndpoints.cs|? await db.DomainObjects.AsNoTracking().Where(group => group.CompositeTypeId == ClassificationTrees.GroupTypeId)"] =
            Service("возвращает занятые коды деревьев для ограничения удаления: учитываются действующие и архивные группы"),
        ["BHS.CRG.Infrastructure/Backup/BackupService.ClassificationTrees.cs|var all = await db.DomainObjects.AsNoTracking().Include(row => row.Facet)"] =
            Service("сверяет целостность восстановленного дерева, включая архивных потомков"),
        ["BHS.CRG.Infrastructure/Backup/BackupService.ClassificationTrees.cs|var current = await db.DomainObjects.AsNoTracking().Include(row => row.Facet)"] =
            Service("проверяет идентичность при импорте, включая коллизии с архивными узлами и другими записями"),
        ["BHS.CRG.Infrastructure/Persistence/ClassificationGroupRows.cs|await db.DomainObjects.Where(row => row.Id == group.Id && row.CompositeTypeId == ClassificationTrees.GroupTypeId"] =
            Service("условно архивирует ранее найденный узел под замком дерева"),
        ["BHS.CRG.Infrastructure/Persistence/ClassificationGroupRows.cs|db.DomainObjects.Where(group => group.CompositeTypeId == ClassificationTrees.GroupTypeId"] =
            Service("база чтения узлов; выбор родителей и фильтры ограничивают результат действующими группами"),
        ["BHS.CRG.Infrastructure/Persistence/ClassificationGroupRows.cs|var version = await db.DomainObjects.Where(row => row.Id == group.Id).Select(row => row.RowVersion).SingleAsync(ct);"] =
            Service("перечитывает версию только что архивированного узла"),
    };
}
