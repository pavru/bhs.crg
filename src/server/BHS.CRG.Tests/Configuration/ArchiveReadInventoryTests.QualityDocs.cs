namespace BHS.CRG.Tests.Configuration;

public partial class ArchiveReadInventoryTests
{
    private static Dictionary<string, Row> QualityDocumentReads() => new(StringComparer.Ordinal)
    {
        ["BHS.CRG.Infrastructure/Persistence/DomainObjectRepository.cs|await Db.DomainObjects.AsNoTracking().Include(row => row.Facet)"] =
            Documents("чтение документов комплекта с фасетой для проверки ключей сертификатов"),
        ["BHS.CRG.Infrastructure/Persistence/DomainObjectRepository.cs|await Db.DomainObjects.AsNoTracking()"] =
            Service("предпросчёт ключей читает документы и сохранённые карточки, включая архивные с действующими связями"),
    };
}
