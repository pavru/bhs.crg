namespace BHS.CRG.Tests.Configuration;

public partial class ArchiveReadInventoryTests
{
    private static readonly Dictionary<string, Row> Reads = CoreAndModuleReads().Concat(WorkTypeGroupReads())
        .ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);

    private static Dictionary<string, Row> WorkTypeGroupReads() => new(StringComparer.Ordinal)
    {
        ["BHS.CRG.Api/Modules/Ports/ModuleCatalogReferenceGuard.cs|held = await records.ReadForUpdateAsync(ids, ct);"] =
            Service("чтение под блокировкой для проверки, что модуль не записывает новые ссылки на архивные карточки"),
        ["BHS.CRG.Api/Endpoints/Core/WorkTypeGroupEndpoints.cs|join card in db.DomainObjects on membership.WorkTypeId equals card.Id"] =
            Seen("выдаёт только связи для показа групп существующих карточек, включая архивные записи каталога"),
        ["BHS.CRG.Api/Endpoints/Core/WorkTypeGroupEndpoints.cs|join workType in db.DomainObjects on membership.WorkTypeId equals workType.Id"] =
            Seen("объясняет отказ архива группы всеми назначенными видами работ, включая архивные"),
        ["BHS.CRG.Infrastructure/Backup/BackupService.WorkTypeGroups.cs|var validRecords = db.DomainObjects.Where(x => x.Facet == null && typeIds.Contains(x.CompositeTypeId)).Select(x => x.Id);"] =
            Service("сохраняет назначения видов работ вместе с архивными карточками справочника"),
        ["BHS.CRG.Infrastructure/Backup/BackupService.WorkTypeGroups.cs|var cards = await db.DomainObjects.Where(x => incomingSets.Contains(x.Id))"] =
            Service("проверяет цели восстанавливаемых назначений, включая архивные карточки"),
        ["BHS.CRG.Api/Endpoints/Core/NomenclatureGroupEndpoints.cs|.Join(db.DomainObjects, m => m.PositionId, card => card.Id,"] =
            Seen("при отказе архива группы показывает всех держателей, включая архивные позиции"),
        ["BHS.CRG.Api/Endpoints/Core/NomenclatureGroupEndpoints.cs|await using var locked = await objects.ReadForUpdateAsync([id], ct);"] =
            Service("чтение под блокировкой: новые назначения требуют действующей позиции, сохранённые можно снять"),
        ["BHS.CRG.Api/Endpoints/Core/NomenclatureGroupEndpoints.cs|var query = db.DomainObjects.AsNoTracking().Where(x => x.ScopeLevel == CatalogScope.System && x.Facet == null);"] =
            Service("база чтения системных карточек; выбор и показ различает обязательный RecordsFor"),
        ["BHS.CRG.Infrastructure/Backup/BackupService.NomenclatureGroups.cs|var validPositions = await db.DomainObjects.CountAsync(card =>"] =
            Service("проверяет существование сохраняемых карточек при восстановлении, включая архивные и вышедшие из семейства"),
    };
}
