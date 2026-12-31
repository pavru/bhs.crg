using BHS.CRG.Tests.Integration;
using BHS.CRG.Tests.Onec;

namespace BHS.CRG.Tests.Configuration;

public partial class ArchiveReadInventoryTests
{
    private static Dictionary<string, Row> WithOnecReads(Dictionary<string, Row> reads)
    {
        reads.Add(
            "BHS.CRG.Application/Documents/CoreCatalogProjection.cs|return objects.FindAsync(row => ids.Contains(row.CompositeTypeId) && row.Facet == null, ct);",
            Service("инвентаризация считает действующие и архивные карточки раздельно"));
        reads.Add(
            "BHS.CRG.Application/Documents/CoreCatalogProjection.cs|var valid = (await objects.FindAsync(row => ids.Contains(row.Id) && targetIds.Contains(row.CompositeTypeId)",
            Shown("инвентаризация и проекция сверяют сохранённую ссылку на единицу или вид работы, включая архивную цель"));
        reads.Add(
            "BHS.CRG.Application/Documents/CoreCatalogTransition.cs|var units = await objects.FindAsync(row => ids.Contains(row.CompositeTypeId) && row.Facet == null",
            Choice("предварительная сверка предлагает действующие системные единицы",
                nameof(CoreCatalogTransitionTests.PreviewGroupsTextUnitsFromTheWholeFamilyAndChangesVersionWithItsInputs)));
        reads.Add(
            "BHS.CRG.Api/Endpoints/Onec/OnecMatchEndpoints.cs|await using var targetLock = targetId is { } id ? await records.ReadForUpdateAsync([id], ct) : null;",
            Service("блокировка цели, пригодность проверяется под замком выборкой RecordsFor.Choice"));
        reads.Add(
            "BHS.CRG.Api/Endpoints/Onec/OnecMatchTargets.cs|var records = db.DomainObjects.AsNoTracking().Where(row =>",
            ByPurpose("выбор исключает архив, выдача сохранённой связи показывает статус цели",
                nameof(OnecNomenclatureApiTests.Matching_choices_exclude_archived_and_non_system_targets),
                nameof(OnecNomenclatureApiTests.Matching_removes_an_existing_link_even_when_a_side_is_ineligible)));
        reads.Add(
            "BHS.CRG.Api/Endpoints/Onec/OnecMatchTargets.cs|var units = await sender.Send(new CommonDataRefsByIdsQuery(family.Keys.ToArray(), ids), ct);",
            Shown("название уже заданной единицы позиции, включая архивную единицу"));
        reads.Add(
            "BHS.CRG.Infrastructure/Backup/BackupService.OnecNomenclature.cs|var found = await db.DomainObjects.CountAsync(row => batch.Contains(row.Id), ct);",
            Service("для восстановления проверяется существование цели, включая архивные записи"));
        reads.Add(
            "BHS.CRG.Infrastructure/Generation/EntityResolver.QualityReferences.cs|db.DomainObjects.AsNoTracking().Where(row => row.Facet == null",
            Service("история читает тип уже указанной карточки и проверяет однозначность имени с учётом архивных тёзок"));
        reads.Add(
            "BHS.CRG.Infrastructure/Persistence/RecordArchive.cs|await using var rows = await objects.ReadForUpdateAsync([id], ct);",
            Service("архивирование и возврат проверяют фактический тип под замком карточки"));
        reads.Add(
            "BHS.CRG.Infrastructure/Persistence/DocumentTypeRepository.cs|await LockAsync($\"LOCK TABLE domain_objects IN ROW EXCLUSIVE MODE NOWAIT\", ct,",
            Service("блокировка перед записью карточек удерживает порядок с восстановлением"));
        return reads;
    }
}
