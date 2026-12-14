using System.Linq.Expressions;
using System.Text.Json;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.DataSets;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Objects;

namespace BHS.CRG.Tests.QualityDocs;

// AsTask: callbacks и проверки исключений требуют Task; ValueTask потребляется один раз.

/// <summary>
/// Предупреждение о правке полей-идентификаторов (issue #584): изменение состава ИЛИ порядка
/// компонентов ключа осиротит все заведённые связки разом, и молча — документ выпустится без
/// сертификатов, а ошибки в UI не будет.
/// </summary>
public class IdentityImpactHandlerTests
{
    private sealed class EmptyScopeSubtree : IScopeSubtree
    {
        public Task<IReadOnlyList<Guid>> SetIdsUnderAsync(CatalogScope scope, Guid? id, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<Guid>>([]);
    }

    private sealed class EmptyDocumentReader : IDocumentReferenceSourceReader
    {
        public Task<IReadOnlyList<DomainObject>> ReadDocumentReferenceSourcesAsync(Guid[] ids, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<DomainObject>>([]);
    }

    private sealed class BindingReader(IReadOnlyList<DataSetBinding> bindings) : IEffectiveDataSetBindingReader
    {
        public Task<IReadOnlyList<DataSetBinding>> ReadAsync(CancellationToken ct) => Task.FromResult(bindings);
    }

    private sealed class FakeRepo<T>(IReadOnlyList<T> items) : IRepository<T> where T : Domain.Common.Entity
    {
        public Task<IReadOnlyList<T>> GetAllAsync(CancellationToken ct = default) => Task.FromResult(items);
        public Task<T?> GetByIdAsync(Guid id, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<T>> FindAsync(Expression<Func<T, bool>> p, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<T>>(items.Where(p.Compile()).ToArray());
        public Task AddAsync(T e, CancellationToken ct = default) => throw new NotImplementedException();
        public void Update(T e) => throw new NotImplementedException();
        public void Remove(T e) => throw new NotImplementedException();
        public Task SaveChangesAsync(CancellationToken ct = default) => throw new NotImplementedException();
    }

    private static DocumentType Material(string schema)
        => DocumentType.Create("Материал", "MAT", DocumentTypeKind.Composite, null, JsonDocument.Parse(schema), TypeOwner.Core, TypeVisibility.Shared);

    private const string TwoKeys = """
        { "fields": [
            { "key": "Наименование", "tags": ["identity"] },
            { "key": "Артикул", "tags": ["identity"] },
            { "key": "Кач", "type": "complex", "tags": ["material.qualityDocLink"] } ] }
        """;

    private static IdentityImpactHandler Handler(DocumentType type, int linkCount)
        => new(new FakeRepo<DocumentType>([type]),
            new FakeRepo<MaterialQualityLink>([.. Enumerable.Range(0, linkCount)
                .Select(i => MaterialQualityLink.Create(CatalogScope.System, null, $"ключ-{i}", Guid.NewGuid()))]),
            new FakeRepo<DomainObject>([]), new EmptyScopeSubtree(), new BindingReader([]),
            new FakeRepo<DataSetSource>([]), new EmptyDocumentReader(), new FakeRepo<QualityDocument>([]),
            new FakeRepo<PrimitiveType>([]));

    private static Task<IdentityImpact> Run(DocumentType type, string draft, int linkCount = 3)
        => Handler(type, linkCount).Handle(new IdentityImpactQuery(type.Id, JsonDocument.Parse(draft)), default).AsTask();

    [Fact]
    public async Task UnchangedSchema_NothingToWarnAbout()
    {
        var impact = await Run(Material(TwoKeys), TwoKeys);
        Assert.False(impact.Changed);
        Assert.Equal(0, impact.AffectedLinks);
    }

    /// <summary>Правка, не касающаяся идентичности (заголовок, новое обычное поле), тревоги не поднимает —
    /// иначе предупреждение обесценилось бы и его перестали бы читать.</summary>
    [Fact]
    public async Task UnrelatedFieldAdded_NotChanged()
    {
        var draft = """
            { "fields": [
                { "key": "Наименование", "tags": ["identity"] },
                { "key": "Артикул", "tags": ["identity"] },
                { "key": "Примечание" },
                { "key": "Кач", "type": "complex", "tags": ["material.qualityDocLink"] } ] }
            """;
        Assert.False((await Run(Material(TwoKeys), draft)).Changed);
    }

    [Fact]
    public async Task IdentityFieldAdded_AllLinksAffected()
    {
        var draft = """
            { "fields": [
                { "key": "Наименование", "tags": ["identity"] },
                { "key": "Артикул", "tags": ["identity"] },
                { "key": "Производитель", "tags": ["identity"] },
                { "key": "Кач", "type": "complex", "tags": ["material.qualityDocLink"] } ] }
            """;
        var impact = await Run(Material(TwoKeys), draft);
        Assert.True(impact.Changed);
        Assert.Equal(["Наименование", "Артикул"], impact.Before);
        Assert.Equal(["Наименование", "Артикул", "Производитель"], impact.After);
        Assert.Equal(3, impact.AffectedLinks);   // осиротеют ВСЕ: ключ у материалов общий
    }

    [Fact]
    public async Task TagRemoved_AllLinksAffected()
    {
        var draft = """
            { "fields": [
                { "key": "Наименование", "tags": ["identity"] },
                { "key": "Артикул" },
                { "key": "Кач", "type": "complex", "tags": ["material.qualityDocLink"] } ] }
            """;
        var impact = await Run(Material(TwoKeys), draft);
        Assert.True(impact.Changed);
        Assert.Equal(["Наименование"], impact.After);
    }

    /// <summary>Перенумерация состав не меняет, но меняет ПОРЯДОК склейки — то есть все ключи.</summary>
    [Fact]
    public async Task Renumbering_ChangesKeysToo()
    {
        var draft = """
            { "fields": [
                { "key": "Наименование", "tags": ["identity:2"] },
                { "key": "Артикул", "tags": ["identity:1"] },
                { "key": "Кач", "type": "complex", "tags": ["material.qualityDocLink"] } ] }
            """;
        var impact = await Run(Material(TwoKeys), draft);
        Assert.True(impact.Changed);
        Assert.Equal(["Артикул", "Наименование"], impact.After);
    }

    /// <summary>Черновик — ПРОЕКЦИЯ: сохранённая схема типа после расчёта та же, иначе предпросчёт
    /// записал бы несохранённое в базу первым же чужим SaveChanges.</summary>
    [Fact]
    public async Task DraftDoesNotTouchStoredSchema()
    {
        var type = Material(TwoKeys);
        var before = type.Schema.RootElement.GetRawText();
        await Run(type, """{ "fields": [] }""");
        Assert.Equal(before, type.Schema.RootElement.GetRawText());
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
        var handler = new IdentityImpactHandler(new FakeRepo<DocumentType>([type]),
            new FakeRepo<MaterialQualityLink>([firstDoc, secondDoc]), new FakeRepo<DomainObject>([first, second]),
            new EmptyScopeSubtree(), new BindingReader([]), new FakeRepo<DataSetSource>([]), new EmptyDocumentReader(),
            new FakeRepo<QualityDocument>([]), new FakeRepo<PrimitiveType>([]));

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
        var handler = new IdentityImpactHandler(new FakeRepo<DocumentType>([baseType, type, document]),
            new FakeRepo<MaterialQualityLink>([link]), new FakeRepo<DomainObject>([catalogRow, documentRow]),
            new EmptyScopeSubtree(), new BindingReader(bindings), new FakeRepo<DataSetSource>([]), new EmptyDocumentReader(),
            new FakeRepo<QualityDocument>([]), new FakeRepo<PrimitiveType>([]));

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
        var handler = new IdentityImpactHandler(new FakeRepo<DocumentType>([type]),
            new FakeRepo<MaterialQualityLink>([link]), new FakeRepo<DomainObject>([row]), new EmptyScopeSubtree(),
            new BindingReader([]), new FakeRepo<DataSetSource>([]), new EmptyDocumentReader(), new FakeRepo<QualityDocument>([]),
            new FakeRepo<PrimitiveType>([]));
        using var draft = JsonDocument.Parse(type.Schema.RootElement.GetRawText().Replace("\"string\"", "\"text\"", StringComparison.Ordinal));

        var unchanged = await handler.Handle(new(type.Id, draft), default);
        var changed = await handler.Handle(new(type.Id, type.Schema, [new(row.Id, ReferenceData("фланец", unit).RootElement)]), default);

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
        var handler = new IdentityImpactHandler(new FakeRepo<DocumentType>([type]),
            new FakeRepo<MaterialQualityLink>([local, global]), new FakeRepo<DomainObject>([first, second]),
            new EmptyScopeSubtree(), new BindingReader([]), new FakeRepo<DataSetSource>([]), new EmptyDocumentReader(),
            new FakeRepo<QualityDocument>([]), new FakeRepo<PrimitiveType>([]));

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
