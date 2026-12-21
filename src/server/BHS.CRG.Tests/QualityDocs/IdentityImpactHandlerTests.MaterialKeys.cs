using System.Text.Json;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.DataSets;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Objects;

namespace BHS.CRG.Tests.QualityDocs;

public partial class IdentityImpactHandlerTests
{
    private sealed class EmptyScopeSubtree : IScopeSubtree
    {
        public Task<IReadOnlyList<Guid>> SetIdsUnderAsync(CatalogScope scope, Guid? id, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<Guid>>([]);
    }

    private sealed class BindingReader(IReadOnlyList<DataSetBinding> bindings) : IEffectiveDataSetBindingReader
    {
        public Task<IReadOnlyList<DataSetBinding>> ReadAsync(CancellationToken ct) => Task.FromResult(bindings);
    }

    [Fact]
    public async Task UnrelatedNestedFieldDoesNotChangeSavedKeys()
    {
        var type = ReferenceMaterial();
        using var empty = JsonDocument.Parse("""{"fields":[]}""");
        var detail = DocumentType.Create("Примечание", "Note", DocumentTypeKind.Composite, null,
            empty, TypeOwner.Core, TypeVisibility.Shared);
        var document = DocumentType.Create("Акт", "Act", DocumentTypeKind.Document, null,
            empty, TypeOwner.Core, TypeVisibility.Shared);
        using var draft = JsonDocument.Parse($$"""
            {"fields":[{"key":"Примечание","type":"complex","typeId":"{{detail.Id}}"}]}
            """);
        var handler = new MaterialIdentityImpactHandler(new FakeRepo<DocumentType>([type, detail, document]),
            new FakeRepo<MaterialQualityLink>([]), new FakeRepo<DomainObject>([]),
            new EmptyScopeSubtree(), new BindingReader([]));

        var impact = await handler.Handle(new(document.Id, draft), default);

        Assert.False(impact.Changed);
        Assert.Equal(0, impact.AffectedLinks);
    }

    [Theory]
    [InlineData(true, false, "штука", 2)]
    [InlineData(false, false, "штука", 0)]
    [InlineData(false, true, "штука", 2)]
    [InlineData(false, true, "шт", 0)]
    public async Task UnitReplacement_PreservesScopeAndPriority(
        bool sameScope, bool systemFirst, string secondUnit, int conflicts)
    {
        var type = Material(TwoKeys.Replace("Артикул", "ЕдИзм", StringComparison.Ordinal));
        string[] fields = ["Наименование", "ЕдИзм"];
        Guid? firstScope = systemFirst ? null : Guid.NewGuid();
        var secondScope = sameScope ? firstScope : Guid.NewGuid();
        var firstLevel = systemFirst ? CatalogScope.System : CatalogScope.Construction;
        var first = DomainObject.Create(type.Id, "Муфта", JsonDocument.Parse(
            """{"Наименование":"Муфта","ЕдИзм":"шт."}"""), firstLevel, firstScope);
        var second = DomainObject.Create(type.Id, "Муфта", JsonSerializer.SerializeToDocument(
            new Dictionary<string, string> { ["Наименование"] = "Муфта", ["ЕдИзм"] = secondUnit }),
            CatalogScope.Construction, secondScope);
        var firstDoc = MaterialQualityLink.Create(firstLevel, firstScope,
            MaterialIdentity.KeyOf(first.Data.RootElement, fields), Guid.NewGuid());
        var secondDoc = MaterialQualityLink.Create(CatalogScope.Construction, secondScope,
            MaterialIdentity.KeyOf(second.Data.RootElement, fields), Guid.NewGuid());
        var unit = JsonSerializer.SerializeToElement(new Dictionary<string, object>
        {
            ["Наименование"] = "Муфта",
            ["ЕдИзм"] = new Dictionary<string, object> { ["$ref"] = "catalog", ["entryId"] = Guid.NewGuid() },
        });
        var handler = new MaterialIdentityImpactHandler(new FakeRepo<DocumentType>([type]),
            new FakeRepo<MaterialQualityLink>([firstDoc, secondDoc]), new FakeRepo<DomainObject>([first, second]),
            new EmptyScopeSubtree(), new BindingReader([]));

        using var draft = JsonDocument.Parse("""
            { "fields": [
              { "key": "Наименование", "type": "string", "tags": ["identity"] },
              { "key": "ЕдИзм", "type": "complex", "tags": ["identity"] },
              { "key": "Кач", "type": "complex", "tags": ["material.qualityDocLink"] } ] }
            """);
        var impact = await handler.Handle(new(type.Id, draft, [new(first.Id, unit), new(second.Id, unit)]), default);

        Assert.True(impact.Changed);
        Assert.Equal(impact.Before, impact.After);
        Assert.Equal(2, impact.AffectedLinks);
        Assert.Equal(0, impact.LostLinks);
        Assert.Equal(conflicts, impact.ConflictingLinks);
        Assert.Equal("шт.", first.Data.RootElement.GetProperty("ЕдИзм").GetString());
        Assert.Equal(secondUnit, second.Data.RootElement.GetProperty("ЕдИзм").GetString());
        Assert.Equal(MaterialIdentity.KeyOf(first.Data.RootElement, fields), firstDoc.MaterialKey);
        Assert.Equal(MaterialIdentity.KeyOf(second.Data.RootElement, fields), secondDoc.MaterialKey);
    }

    [Theory]
    [InlineData("муфта", "другая", false, false)]
    [InlineData("фланец", "муфта", false, false)]
    [InlineData("муфта", "другая", true, false)]
    [InlineData("муфта", "другая", true, true)]
    public async Task SchemaEdit_NoticesMaterialThatDiffersFromCatalogCard(string oldKey, string newKey,
        bool fromDataSet, bool usesMaterialBaseType)
    {
        using var baseSchema = JsonDocument.Parse("""{"fields":[]}""");
        var baseType = DocumentType.Create("Основа", "Basis", DocumentTypeKind.Composite, null, baseSchema,
            TypeOwner.Core, TypeVisibility.Shared);
        var type = DocumentType.Create("Материал", "MAT", DocumentTypeKind.Composite, baseType.Id, JsonDocument.Parse("""
            {"fields":[{"key":"Наименование","tags":["identity"]},{"key":"Артикул"},
              {"key":"Кач","type":"complex","tags":["material.qualityDocLink"]}]}
            """), TypeOwner.Core, TypeVisibility.Shared);
        using var draft = JsonDocument.Parse("""
            {"fields":[{"key":"Наименование"},{"key":"Артикул","tags":["identity"]},
              {"key":"Кач","type":"complex","tags":["material.qualityDocLink"]}]}
            """);
        var target = usesMaterialBaseType ? baseType.Id : type.Id;
        var document = DocumentType.Create("Акт", "Act", DocumentTypeKind.Document, null, JsonDocument.Parse($$"""
            {"fields":[{"key":"Материалы","type":"array","typeId":"{{target}}"}]}
            """), TypeOwner.Core, TypeVisibility.Shared);
        var catalogRow = DomainObject.Create(type.Id, "Муфта", JsonDocument.Parse(
            """{"Наименование":"муфта","Артикул":"муфта"}"""), CatalogScope.System, null);
        var documentData = fromDataSet ? JsonDocument.Parse("{}") : JsonSerializer.SerializeToDocument(new
        {
            Материалы = new[] { new { Наименование = oldKey, Артикул = newKey } },
        });
        var documentRow = DomainObject.Create(document.Id, "Акт", documentData, CatalogScope.Set, Guid.NewGuid());
        documentRow.EnsureFacet();
        var bindings = fromDataSet ? new[] { DataSetBinding.For(documentRow.Id, Guid.NewGuid(), "Материалы", "{}") } : [];
        var link = MaterialQualityLink.Create(CatalogScope.System, null, "муфта", Guid.NewGuid());
        var handler = new MaterialIdentityImpactHandler(new FakeRepo<DocumentType>([baseType, type, document]),
            new FakeRepo<MaterialQualityLink>([link]), new FakeRepo<DomainObject>([catalogRow, documentRow]),
            new EmptyScopeSubtree(), new BindingReader(bindings));

        var impact = await handler.Handle(new(type.Id, draft), default);

        Assert.True(impact.Changed);
        Assert.Equal(1, impact.AffectedLinks);
        Assert.Equal(fromDataSet ? 0 : 1, impact.ConflictingLinks);
        Assert.Equal(fromDataSet ? 1 : 0, impact.UnverifiedLinks);
    }

    [Fact]
    public async Task LegacyLink_StaysSelectedUntilItsTextComponentChanges()
    {
        var type = ReferenceMaterial();
        var unit = Guid.NewGuid();
        var row = DomainObject.Create(type.Id, "Муфта", ReferenceData("муфта", unit), CatalogScope.System, null);
        var key = MaterialIdentity.KeyOf(row.Data.RootElement, ["Наименование", "ЕдИзм"]);
        var link = MaterialQualityLink.Create(CatalogScope.System, null, key, Guid.NewGuid());
        var handler = new MaterialIdentityImpactHandler(new FakeRepo<DocumentType>([type]),
            new FakeRepo<MaterialQualityLink>([link]), new FakeRepo<DomainObject>([row]), new EmptyScopeSubtree(), new BindingReader([]));
        using var draft = JsonDocument.Parse(type.Schema.RootElement.GetRawText().Replace("\"string\"", "\"text\"", StringComparison.Ordinal));

        var unchanged = await handler.Handle(new(type.Id, draft), default);
        var changed = await handler.Handle(new(type.Id, type.Schema, [new(row.Id, ReferenceData("фланец", unit).RootElement)]), default);

        Assert.False(unchanged.Changed);
        Assert.Equal(0, unchanged.AffectedLinks);
        Assert.Equal(0, unchanged.LostLinks);
        Assert.Equal(1, changed.AffectedLinks);
        Assert.Equal(0, changed.ConflictingLinks);
    }

    [Fact]
    public async Task DifferentSets_PreserveTheLocalAndGlobalWinners()
    {
        var type = ReferenceMaterial();
        var firstSet = Guid.NewGuid();
        var secondSet = Guid.NewGuid();
        var initial = ReferenceData("муфта", Guid.NewGuid());
        var first = DomainObject.Create(type.Id, "Муфта", initial, CatalogScope.Set, firstSet);
        var second = DomainObject.Create(type.Id, "Муфта", initial, CatalogScope.Set, secondSet);
        var old = MaterialIdentity.KeyOf(initial.RootElement, ["Наименование", "ЕдИзм"], new HashSet<string> { "ЕдИзм" });
        var local = MaterialQualityLink.Create(CatalogScope.Set, firstSet, old, Guid.NewGuid());
        var global = MaterialQualityLink.Create(CatalogScope.System, null, old, Guid.NewGuid());
        var handler = new MaterialIdentityImpactHandler(new FakeRepo<DocumentType>([type]),
            new FakeRepo<MaterialQualityLink>([local, global]), new FakeRepo<DomainObject>([first, second]),
            new EmptyScopeSubtree(), new BindingReader([]));

        var impact = await handler.Handle(new(type.Id, type.Schema,
            [new(first.Id, ReferenceData("муфта", Guid.NewGuid()).RootElement),
                new(second.Id, ReferenceData("муфта", Guid.NewGuid()).RootElement)]), default);

        Assert.Equal(2, impact.AffectedLinks);
        Assert.Equal(0, impact.ConflictingLinks);
        Assert.Equal(0, impact.LostLinks);
    }

    private static DocumentType ReferenceMaterial() => Material("""
        {"fields":[{"key":"Наименование","type":"string","tags":["identity:1"]},
          {"key":"ЕдИзм","type":"complex","tags":["identity:2"]},
          {"key":"Кач","type":"complex","tags":["material.qualityDocLink"]}]}
        """);

    private static JsonDocument ReferenceData(string name, Guid unit) => JsonSerializer.SerializeToDocument(new
    {
        Наименование = name,
        ЕдИзм = new Dictionary<string, object> { ["$ref"] = "catalog", ["entryId"] = unit },
    });
}
