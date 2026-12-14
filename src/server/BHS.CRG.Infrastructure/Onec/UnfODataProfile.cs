using System.Xml;
using System.Xml.Linq;

namespace BHS.CRG.Infrastructure.Onec;

internal static class UnfODataProfile
{
    internal sealed record Catalog(
        string Name, (string Name, string Type)[] Fields, (string Name, string Target)[] Navigation)
    {
        internal string Projection => string.Join(',', Fields.Select(property => property.Name));
    }

    internal sealed record Direction(string Name, Catalog Catalog, string[] OptionalStrings,
        string? TypeField = null, string? TypeValue = null);

    internal enum ProjectHierarchy { Flat, Parents, Folders }

    internal sealed record Publication(string Projects, string ItemType,
        string StockValue, string WorkValue, string[] OptionalUnitStrings)
    {
        internal Direction[] Directions(ProjectHierarchy observedHierarchy) =>
        [
            new("projects", ProjectCatalog(observedHierarchy), []),
            new("stock", Nomenclature with { Fields = [.. Nomenclature.Fields, (ItemType, "Edm.String")] },
                [], ItemType, StockValue),
            new("work-types", Nomenclature with { Fields = [.. Tree, (CategoryKey, "Edm.Guid"), (ItemType, "Edm.String")] },
                [], ItemType, WorkValue),
            new("units", Unit, OptionalUnitStrings)
        ];

        private Catalog ProjectCatalog(ProjectHierarchy hierarchy)
        {
            (string Name, string Type)[] fields = hierarchy switch
            {
                ProjectHierarchy.Flat => Common,
                ProjectHierarchy.Parents => [.. Common, ("Parent_Key", "Edm.Guid")],
                _ => [.. Common, ("Parent_Key", "Edm.Guid"), ("IsFolder", "Edm.Boolean")]
            };
            return new(Projects, fields, hierarchy == ProjectHierarchy.Flat ? [] : [("Parent", Projects)]);
        }
    }

    internal sealed record Selection(Direction Direction, string[] OptionalStrings)
    {
        internal string Projection => string.Join(',', Direction.Catalog.Fields.Select(property => property.Name)
            .Concat(OptionalStrings));
    }

    private const string NomenclatureName = "Catalog_Номенклатура";
    private const string CategoryName = "Catalog_КатегорииНоменклатуры";
    private const string UnitName = "Catalog_КлассификаторЕдиницИзмерения";
    internal const string UnitKey = "ЕдиницаИзмерения_Key";
    internal const string CategoryKey = "КатегорияНоменклатуры_Key";
    internal const string Article = "Артикул";
    internal const string UnitFullDescription = "НаименованиеПолное";
    internal const string UnitInternationalAbbreviation = "МеждународноеСокращение";
    private const string StandardOData = "StandardODATA";

    private static readonly (string Name, string Type)[] Common =
    [
        ("Ref_Key", "Edm.Guid"), ("Code", "Edm.String"), ("Description", "Edm.String"), ("DeletionMark", "Edm.Boolean")
    ];
    private static readonly (string Name, string Type)[] Tree =
    [
        .. Common, ("DataVersion", "Edm.String"), ("IsFolder", "Edm.Boolean"),
        ("Parent_Key", "Edm.Guid"), (UnitKey, "Edm.Guid")
    ];

    internal static readonly Catalog Nomenclature = new(NomenclatureName,
        [.. Tree, (Article, "Edm.String"), (CategoryKey, "Edm.Guid")],
        [("ЕдиницаИзмерения", UnitName), ("КатегорияНоменклатуры", CategoryName)]);
    internal static readonly Catalog Category = new(CategoryName,
        Tree, [("ЕдиницаИзмерения", UnitName)]);
    internal static readonly Catalog Unit = new(UnitName, Common, []);
    internal static readonly Publication Standard = new("Catalog_Проекты", "ТипНоменклатуры",
        "Запас", "ВидРабот", [UnitFullDescription, UnitInternationalAbbreviation]);

    private static readonly XNamespace Edmx = "http://schemas.microsoft.com/ado/2007/06/edmx";
    private static readonly XNamespace Edm = "http://schemas.microsoft.com/ado/2009/11/edm";
    private static readonly XNamespace Metadata = "http://schemas.microsoft.com/ado/2007/08/dataservices/metadata";

    internal static async Task ValidateAsync(Stream stream, CancellationToken ct)
    {
        var (schema, container) = await ReadMetadataAsync(stream, ct);
        if (!ValidateCatalog(schema, container, Nomenclature)
            || !ValidateCatalog(schema, container, Category)
            || !ValidateCatalog(schema, container, Unit))
            throw new OnecODataException("incompatible-metadata");
    }

    internal static async Task<(Direction Direction, Selection? Selection)[]> InspectAsync(
        Stream stream, Publication publication, CancellationToken ct)
    {
        var (schema, container) = await ReadMetadataAsync(stream, ct);
        var categoriesAvailable = ValidateCatalog(schema, container, Category);
        var unitsAvailable = ValidateCatalog(schema, container, Unit);
        var project = Find(schema, "EntityType", "Name", publication.Projects);
        var hierarchy = Find(project, "Property", "Name", "IsFolder") is not null ? ProjectHierarchy.Folders
            : Find(project, "Property", "Name", "Parent_Key") is not null ? ProjectHierarchy.Parents
            : ProjectHierarchy.Flat;
        return publication.Directions(hierarchy).Select(direction =>
        {
            var catalog = direction.Catalog;
            if (!ValidateCatalog(schema, container, catalog)
                || direction.TypeField is not null && (!categoriesAvailable || !unitsAvailable))
                return (direction, (Selection?)null);
            var type = Find(schema, "EntityType", "Name", catalog.Name);
            var optional = direction.OptionalStrings.Where(name =>
                (string?)Find(type, "Property", "Name", name)?.Attribute("Type") == "Edm.String");
            return (direction, (Selection?)new Selection(direction, optional.ToArray()));
        }).ToArray();
    }

    private static async Task<(XElement Schema, XElement Container)> ReadMetadataAsync(Stream stream, CancellationToken ct)
    {
        var settings = new XmlReaderSettings
        {
            Async = true,
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = OnecODataClient.MaxMetadataBytes
        };

        XDocument document;
        try
        {
            using var reader = XmlReader.Create(stream, settings);
            document = await XDocument.LoadAsync(reader, LoadOptions.None, ct);
        }
        catch (XmlException)
        {
            throw new OnecODataException("incompatible-metadata");
        }

        var services = document.Element(Edmx + "Edmx")?.Element(Edmx + "DataServices");
        var schema = Find(services, "Schema", "Namespace", StandardOData);
        var container = FindContainer(schema);
        if ((string?)services?.Attribute(Metadata + "DataServiceVersion") != "3.0"
            || schema is null || container is null)
            throw new OnecODataException("incompatible-metadata");
        return (schema, container);
    }

    private static bool ValidateCatalog(XElement schema, XElement container, Catalog catalog)
    {
        var qualifiedName = Qualified(catalog.Name);
        var entitySet = Find(container, "EntitySet", "Name", catalog.Name);
        var type = Find(schema, "EntityType", "Name", catalog.Name);
        var keys = type?.Element(Edm + "Key")?.Elements(Edm + "PropertyRef").ToArray();
        if ((string?)entitySet?.Attribute("EntityType") != qualifiedName
            || keys is not [{ } key] || (string?)key.Attribute("Name") != "Ref_Key"
            || (string?)Find(type, "Property", "Name", "Ref_Key")?.Attribute("Nullable") != "false")
            return false;

        return catalog.Fields.All(field =>
                (string?)Find(type, "Property", "Name", field.Name)?.Attribute("Type") == field.Type)
            && catalog.Navigation.All(nav =>
                ValidateNavigation(schema, container, type!, catalog.Name, nav.Name, nav.Target));
    }

    private static bool ValidateNavigation(XElement schema, XElement container, XElement type,
        string source, string navigation, string target)
    {
        var nav = Find(type, "NavigationProperty", "Name", navigation);
        var relation = (string?)nav?.Attribute("Relationship");
        if (relation is null || !relation.StartsWith(StandardOData + ".", StringComparison.Ordinal))
            return false;

        var fromRole = (string?)nav?.Attribute("FromRole");
        var toRole = (string?)nav?.Attribute("ToRole");
        var name = relation[(StandardOData.Length + 1)..];
        var association = Find(schema, "Association", "Name", name);
        if (fromRole is null || toRole is null
            || (string?)Find(association, "End", "Role", fromRole)?.Attribute("Type") != Qualified(source)
            || (string?)Find(association, "End", "Role", toRole)?.Attribute("Type") != Qualified(target))
            return false;

        // УНФ может публиковать Association и EntitySet без отдельного AssociationSet.
        var sets = container.Elements(Edm + "AssociationSet")
            .Where(candidate => (string?)candidate.Attribute("Association") is { } reference
                && (reference == relation || reference == name))
            .Take(2).ToArray();
        return sets.Length == 0 || sets is [{ } set]
            && (string?)Find(set, "End", "Role", fromRole)?.Attribute("EntitySet") == source
            && (string?)Find(set, "End", "Role", toRole)?.Attribute("EntitySet") == target;
    }

    private static XElement? FindContainer(XElement? schema)
    {
        if (schema is null)
            return null;

        var defaults = schema.Elements(Edm + "EntityContainer")
            .Where(container => (string?)container.Attribute(Metadata + "IsDefaultEntityContainer") is "true" or "1")
            .Take(2).ToArray();
        return defaults.Length switch
        {
            0 => Find(schema, "EntityContainer", "Name", "EnterpriseV8"),
            1 => defaults[0],
            _ => null
        };
    }

    private static string Qualified(string name) => $"{StandardOData}.{name}";

    private static XElement? Find(XElement? parent, string element, XName attribute, string value)
    {
        var matches = parent?.Elements(Edm + element).Where(e => (string?)e.Attribute(attribute) == value).Take(2).ToArray();
        return matches is [{ } match] ? match : null;
    }
}
