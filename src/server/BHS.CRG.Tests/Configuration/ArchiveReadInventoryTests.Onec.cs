using BHS.CRG.Tests.Onec;

namespace BHS.CRG.Tests.Configuration;

public partial class ArchiveReadInventoryTests
{
    private static Dictionary<string, Row> WithOnecReads(Dictionary<string, Row> reads)
    {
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
            "BHS.CRG.Application/Documents/CoreCatalogProjection.cs|var valid = (await objects.FindAsync(row => ids.Contains(row.Id) && unitIds.Contains(row.CompositeTypeId)",
            Service("цели уже стоящих ссылок на единицы проверяются вместе с архивными"));
        reads.Add(
            "BHS.CRG.Application/Documents/CoreCatalogProjection.cs|return objects.FindAsync(row => ids.Contains(row.CompositeTypeId) && row.Facet == null, ct);",
            Service("предварительная инвентаризация охватывает все карточки семейства, включая архив"));
        reads.Add(
            "BHS.CRG.Application/QualityDocs/IdentityImpact.cs|var rows = await objectRepo.FindAsync(row => ids.Contains(row.CompositeTypeId)",
            Service("предпросчёт читает архивные материалы и реквизиты документов, включая строки без типа материала"));
        reads.Add(
            "BHS.CRG.Application/QualityDocs/IdentityImpact.cs|: await objectRepo.FindAsync(row => profileTypeIds.Contains(row.CompositeTypeId) && row.ScopeId != null, ct);",
            Service("предпросчёт учитывает профили, которые генерация подмешивает по уровню комплекта"));
        reads.Add(
            "BHS.CRG.Application/QualityDocs/IdentityImpact.cs|var documents = await objectRepo.FindAsync(row => owners.Contains(row.Id) && row.ScopeLevel == CatalogScope.Set",
            Service("предпросчёт выявляет привязанные наборы у документов комплекта, включая сохранённые архивные данные"));
        reads.Add(
            "BHS.CRG.Application/QualityDocs/MaterialBindingDependencies.cs|var documents = await objectRepo.FindAsync(row => ownerIds.Contains(row.Id) && row.ScopeLevel == CatalogScope.Set",
            Service("предпросчёт определяет комплекты документов с затронутыми привязками CSV, включая сохранённые архивные данные"));
        reads.Add(
            "BHS.CRG.Application/QualityDocs/MaterialBindingDependencies.cs|var profiles = await objectRepo.FindAsync(row => row.ScopeId != null && typeIds.Contains(row.CompositeTypeId), ct);",
            Service("предпросчёт учитывает профили, которые генерация подмешивает к документу, включая архивные записи"));
        reads.Add(
            "BHS.CRG.Application/QualityDocs/MaterialDocumentFields.cs|var linked = ids.Length == 0 ? [] : await objectRepo.FindAsync(row => ids.Contains(row.Id), ct);",
            Service("предпросчёт читает цели сохранённых ссылок и базовые карточки, включая архив"));
        reads.Add(
            "BHS.CRG.Infrastructure/Persistence/DomainObjectRepository.cs|await Db.DomainObjects.AsNoTracking().Include(row => row.Facet)",
            Service("предпросчёт получает сохранённые реквизиты и данные плагинов документа"));
        reads.Add(
            "BHS.CRG.Infrastructure/Generation/EntityResolver.cs|var records = await db.DomainObjects.AsNoTracking().Where(row => ids.Contains(row.Id) && row.Facet == null)",
            Shown("названия и типы уже стоящих ссылок в материалах и истории подбора, в том числе из архивных записей"));
        reads.Add(
            "BHS.CRG.Infrastructure/Generation/EntityResolver.QualityReferences.cs|var visible = await db.DomainObjects.AsNoTracking()",
            Service("история проверяет однозначность названия в доступных каталогах с учётом архивных тёзок"));
        return reads;
    }
}
