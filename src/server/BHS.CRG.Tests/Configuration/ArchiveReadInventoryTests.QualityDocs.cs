namespace BHS.CRG.Tests.Configuration;

public partial class ArchiveReadInventoryTests
{
    private static Dictionary<string, Row> QualityDocumentReads() => new(StringComparer.Ordinal)
    {
        ["BHS.CRG.Infrastructure/Persistence/DomainObjectRepository.cs|await Db.DomainObjects.AsNoTracking().Include(row => row.Facet)"] =
            Documents("чтение документов комплекта с фасетой для проверки ключей сертификатов"),
        ["BHS.CRG.Infrastructure/Persistence/DomainObjectRepository.cs|await Db.DomainObjects.AsNoTracking()"] =
            Service("предпросчёт ключей читает документы и сохранённые карточки, включая архивные с действующими связями"),
        ["BHS.CRG.Application/QualityDocs/MaterialDocumentFields.cs|var linked = ids.Length == 0 ? [] : await objectRepo.FindAsync(row => ids.Contains(row.Id), ct);"] =
            Service("предпросчёт ключей читает уже связанные реквизиты и основы, в том числе архивные"),
        ["BHS.CRG.Application/QualityDocs/MaterialIdentityImpact.cs|: await objectRepo.FindAsync(row => profileTypes.Contains(row.CompositeTypeId) && row.ScopeId != null, ct);"] =
            Service("предпросчёт ключей читает профиль по типу и области документа"),
    };
}
