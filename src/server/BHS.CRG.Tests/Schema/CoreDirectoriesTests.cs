using System.Text.Json;
using BHS.CRG.Application.Documents;
using BHS.CRG.Domain.Documents;

namespace BHS.CRG.Tests.Schema;

/// <summary>Чтение справочников ядра по смыслу (<see cref="CoreDirectories" />): тэг и ссылка.</summary>
public class CoreDirectoriesTests
{
    private static DocumentType Type(string schemaJson, Guid? parentId = null) =>
        DocumentType.Create("T", "C", DocumentTypeKind.Composite, parentId, JsonDocument.Parse(schemaJson),
            TypeOwner.Core, TypeVisibility.Shared);

    /// <summary>
    /// Поле, которое подтип исключил, у подтипа не находится, хотя тэг у предка стоит: в форме его нет,
    /// и порт, читавший его, отдавал бы значение, которого человек не видит и не правит.
    /// </summary>
    [Fact]
    public void TaggedKey_не_находит_поле_исключённое_подтипом()
    {
        var parent = Type("""{"fields":[{"key":"Табельный","tags":["employee.personnelNumber"]}]}""");
        var child = Type("""{"fields":[],"excludedFields":["Табельный"]}""", parent.Id);

        Assert.Equal("Табельный", CoreDirectories.TaggedKey(parent, [parent, child], "employee.personnelNumber"));
        Assert.Null(CoreDirectories.TaggedKey(child, [parent, child], "employee.personnelNumber"));
    }

    [Theory]
    [InlineData(DocumentTypeKind.Document, false)]
    [InlineData(DocumentTypeKind.Composite, true)]
    public void KnownUnitTypesSkipsUnsuitableExactCodeBeforeChoosingFallback(DocumentTypeKind kind, bool nomenclature)
    {
        var schema = nomenclature ? """{"fields":[],"tags":["role.nomenclature"]}""" : """{"fields":[]}""";
        var unsuitable = DocumentType.Create("Посторонний тип", CoreRecordTypes.UnitCode, kind, null,
            JsonDocument.Parse(schema), TypeOwner.Core, TypeVisibility.Shared);
        var unrelated = Directory("Warehouse", "Склад", unsuitable.Id);
        var fallback = Directory(CoreRecordTypes.UnitCode.ToLowerInvariant(), "Изменённая подпись");
        var fallbackSubtype = Directory("WarehouseMeasures", "Меры склада", fallback.Id);

        Assert.Empty(CoreDirectories.KnownUnitTypes([unsuitable, unrelated]));
        Assert.True(CoreDirectories.KnownUnitTypes([unsuitable, unrelated, fallback, fallbackSubtype])
            .SetEquals([fallback.Id, fallbackSubtype.Id]));
    }

    [Fact]
    public void KnownUnitTypesExcludesNomenclatureSubtreeFromSystemFamily()
    {
        var units = Directory(CoreRecordTypes.UnitCode, "Единицы");
        var nomenclature = DocumentType.Create("Товары", "Goods", DocumentTypeKind.Composite, units.Id,
            JsonDocument.Parse("""{"fields":[],"tags":["role.nomenclature"]}"""), TypeOwner.Core, TypeVisibility.Shared);
        var goods = Directory("GoodsSubtype", "Расходные материалы", nomenclature.Id);

        Assert.Equal(units.Id, Assert.Single(CoreDirectories.KnownUnitTypes([units, nomenclature, goods])));
    }

    [Fact]
    public void Reference_читает_только_ссылку_на_запись()
    {
        var id = Guid.NewGuid();
        var data = JsonDocument.Parse(
            "{\"ед\":{\"$ref\":\"catalog\",\"entryId\":\"" + id + "\"},\"вписано\":{\"Наименование\":\"м\"}," +
            "\"док\":{\"$ref\":\"document\",\"entryId\":\"" + id + "\"}}").RootElement;

        Assert.Equal(id, CoreDirectories.Reference(data, "ед"));
        Assert.Null(CoreDirectories.Reference(data, "вписано"));
        Assert.Null(CoreDirectories.Reference(data, "док"));
        Assert.Null(CoreDirectories.Reference(data, "нет"));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void KnownUnitTypesPrefersExactCodeAndRequiresUniqueFallback(bool exact, bool duplicate)
    {
        var exactRoot = Directory(CoreRecordTypes.UnitCode, "Точное имя справочника");
        var upper = Directory(CoreRecordTypes.UnitCode.ToUpperInvariant(), "Изменённая подпись");
        var lower = Directory(CoreRecordTypes.UnitCode.ToLowerInvariant(), "Единицы измерения");
        var chosen = exact ? exactRoot : upper;
        var subtype = Directory("ShippingMeasures", "Для отгрузки", chosen.Id);
        var types = new List<DocumentType> { upper, subtype };
        if (duplicate) types.Insert(0, lower);
        if (exact) types.Add(exactRoot);

        var expected = exact || !duplicate ? new[] { chosen.Id, subtype.Id } : [];
        Assert.True(CoreDirectories.KnownUnitTypes(types).SetEquals(expected));
        var family = CoreDirectories.Family(types, CoreRecordTypes.UnitCode);
        if (exact || !duplicate) Assert.True(family!.Keys.ToHashSet().SetEquals(expected));
        else Assert.Null(family);
        Assert.Contains(upper.Id, CoreDirectories.ReferenceFamily(types, CoreRecordTypes.UnitCode)!.Keys);
        if (duplicate) Assert.Contains(lower.Id, CoreDirectories.ReferenceFamily(types, CoreRecordTypes.UnitCode)!.Keys);
    }

    [Fact]
    public void KnownUnitTypesIncludesLegacySupplierDirectoriesAndTheirSubtypes()
    {
        var supplier = Directory("ПоставщикUOM", "Меры поставщика");
        var subtype = Directory("LocalMeasures", "Меры филиала", supplier.Id);
        var classifier = Directory("OKEI", "Классификатор");
        var nomenclature = DocumentType.Create("Товары", "ЕдиницыТовара", DocumentTypeKind.Composite, null,
            JsonDocument.Parse("""{"fields":[],"tags":["role.nomenclature"]}"""), TypeOwner.Core, TypeVisibility.Shared);

        Assert.True(CoreDirectories.KnownUnitTypes([supplier, subtype, classifier, nomenclature])
            .SetEquals([supplier.Id, subtype.Id, classifier.Id]));
        Assert.True(CoreDirectories.IsLegacyArticleField("stockKey", "Артикул поставщика"));
        Assert.False(CoreDirectories.IsLegacyArticleField("stockKey", "Код склада"));
        Assert.True(CoreDirectories.IsLegacyUnitIdentityName("Единица учёта"));
    }

    private static DocumentType Directory(string code, string name, Guid? parent = null) =>
        DocumentType.Create(name, code, DocumentTypeKind.Composite, parent, JsonDocument.Parse("""{"fields":[]}"""),
            TypeOwner.Core, TypeVisibility.Shared);
}
