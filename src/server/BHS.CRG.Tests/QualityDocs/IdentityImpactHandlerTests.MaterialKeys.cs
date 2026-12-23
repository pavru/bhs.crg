using System.Collections;
using System.Text.Json;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.Objects;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.DataSets;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Objects;

namespace BHS.CRG.Tests.QualityDocs;

public partial class IdentityImpactHandlerTests
{
    private sealed class EmptyDocumentReader(IReadOnlyList<DomainObject> rows) : IDocumentReferenceSourceReader
    {
        public Task<IReadOnlyList<DomainObject>> ReadDocumentReferenceSourcesAsync(Guid[] ids, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<DomainObject>>([]);

        public Task<IReadOnlyList<DomainObject>> ReadIdentityImpactSourcesAsync(Guid[] materialTypes, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<DomainObject>>(rows.Where(row => materialTypes.Contains(row.CompositeTypeId)
                || row.ScopeLevel == CatalogScope.Set && row.ScopeId != null && row.IsDocument).ToArray());
    }

    private static MaterialIdentityImpactHandler Preview(DocumentType[] types, MaterialQualityLink[] links,
        DomainObject[] rows, DataSetBinding[]? bindings = null) =>
        new(new FakeRepo<DocumentType>(types), new FakeRepo<MaterialQualityLink>(links), new EmptyDocumentReader(rows),
            new FakeRepo<DocumentSet>([]), new FakeRepo<Section>([]), new BindingReader(bindings ?? []),
            new FakeRepo<DomainObject>(rows), new FakeRepo<QualityDocument>([]),
            new FakeRepo<DataSetSource>([]), new FakeRepo<PrimitiveType>([]));

    private sealed class BindingReader(IReadOnlyList<DataSetBinding> bindings) : IEffectiveDataSetBindingReader
    {
        public Task<IReadOnlyList<DataSetBinding>> ReadAsync(CancellationToken ct) => Task.FromResult(bindings);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task LateCatalogChainRequiresOnlyOneRecalculationOfSourceRows(bool archivedBase, bool preloadedBase)
    {
        var material = Material(TwoKeys);
        var act = DocumentType.Create("Акт", "Act", DocumentTypeKind.Document, null,
            JsonDocument.Parse("""{"fields":[{"key":"Источник","type":"doc-ref"}]}"""), TypeOwner.Core, TypeVisibility.Shared);
        var set = Guid.NewGuid();
        var neutral = Guid.NewGuid();
        var leaf = Card(neutral, JsonDocument.Parse("""{"Наименование":"Муфта","Артикул":"001"}"""));
        var cards = new List<DomainObject> { leaf };
        var now = DateTimeOffset.UtcNow;
        var basis = archivedBase ? DomainObject.Restore(Guid.NewGuid(), neutral, "Основание",
            JsonDocument.Parse("""{"$ref":"catalog"}"""), CatalogScope.System, null, now, now, null, now) : null;
        var depth = RefReader.QualityInputReferencePasses * RefReader.MaxReferenceDepth;
        for (var i = 1; i < depth; i++)
        {
            var previousId = cards[^1].Id;
            var data = basis is null ? CatalogReference(previousId) : JsonDocument.Parse($$"""
                {"_baseRef":"{{basis.Id}}","entryId":"{{previousId}}"}
                """);
            cards.Add(Card(neutral, data));
        }

        var wrapper = Document(JsonDocument.Parse("""{"$ref":"catalog"}"""));
        wrapper.UpdatePluginData(JsonSerializer.SerializeToDocument(new { entryId = cards[^1].Id }));
        var owner = Document(JsonDocument.Parse($$"""
            {"Источник":{"$ref":"instance","instanceId":"{{wrapper.Id}}"} }
            """));
        using var unrelated = JsonDocument.Parse("""{"Примечание":"Другой документ"}""");
        using var warmBase = preloadedBase ? JsonSerializer.SerializeToDocument(new { _baseRef = basis!.Id }) : null;
        var reader = new CountedDocumentReader([owner, wrapper,
            .. Enumerable.Range(0, 500).Select(i => Document(i == 0 && warmBase is not null ? warmBase : unrelated))]);
        if (basis is not null) cards.Add(basis);
        var objectRepo = new FakeRepo<DomainObject>(cards);
        var link = MaterialQualityLink.Create(CatalogScope.Set, set, "муфта | 001", Guid.NewGuid());
        var handler = new MaterialIdentityImpactHandler(new FakeRepo<DocumentType>([material, act]),
            new FakeRepo<MaterialQualityLink>([link]), reader, new FakeRepo<DocumentSet>([]), new FakeRepo<Section>([]),
            new BindingReader([]), objectRepo, new FakeRepo<QualityDocument>([]),
            new FakeRepo<DataSetSource>([]), new FakeRepo<PrimitiveType>([]));
        using var replacement = JsonDocument.Parse("""{"Наименование":"Муфта","Артикул":"002"}""");

        var impact = await handler.Handle(new(material.Id, material.Schema, [new(leaf.Id, replacement.RootElement)]), default);

        Assert.True(impact.Changed);
        Assert.Equal(1, impact.AffectedLinks);
        Assert.Equal(depth + (archivedBase ? 1 : 0), objectRepo.FindCalls);
        // Один проход заполняет кэш, следующие два вычисляют состояние до и после догрузки.
        Assert.Equal(3, reader.Enumerations);

        DomainObject Document(JsonDocument data)
        {
            var row = DomainObject.Create(act.Id, null, data, CatalogScope.Set, set);
            row.EnsureFacet();
            return row;
        }
    }

    [Fact]
    public async Task LateCatalogTailsRespectEachRequisiteVersionBudget()
    {
        var neutral = Guid.NewGuid();
        var savedTail = Card(neutral, JsonDocument.Parse("{}"));
        var draftEnd = Card(neutral, JsonDocument.Parse("{}"));
        var draftTail = Card(neutral, CatalogReference(draftEnd.Id));
        var root = Card(neutral, CatalogReference(savedTail.Id));
        using var replacement = CatalogReference(draftTail.Id);
        var repo = new FakeRepo<DomainObject>([root, savedTail, draftTail, draftEnd]);
        var sources = new MaterialDocumentFields.Sources(new Dictionary<Guid, JsonElement> { [root.Id] = replacement.RootElement },
            repo, new EmptyDocumentReader([]), new FakeRepo<QualityDocument>([]));

        Assert.Null(sources.FindCatalog(root.Id, default, draft: false, remaining: 1));
        Assert.Null(sources.FindCatalog(root.Id, default, draft: true, remaining: 2));
        Assert.True(await sources.LoadMissingAsync(default));

        Assert.Equal(2, repo.FindCalls);
        Assert.NotNull(sources.LoadedObject(root.Id));
        Assert.NotNull(sources.LoadedObject(draftTail.Id));
        Assert.Null(sources.LoadedObject(savedTail.Id));
        Assert.Null(sources.LoadedObject(draftEnd.Id));
    }

    [Fact]
    public async Task LateInheritedCatalogTailUsesTheBudgetOfTheScopeThatCanSeeTheBase()
    {
        var neutral = Guid.NewGuid();
        var construction = Guid.NewGuid();
        var end = Card(neutral, JsonDocument.Parse("{}"));
        var next = Card(neutral, CatalogReference(end.Id));
        var basis = DomainObject.Create(neutral, null, JsonDocument.Parse("""{"$ref":"catalog"}"""),
            CatalogScope.Construction, construction);
        var root = Card(neutral, JsonDocument.Parse($$"""{"_baseRef":"{{basis.Id}}","entryId":"{{next.Id}}"}"""));
        var repo = new FakeRepo<DomainObject>([root, basis, next, end]);
        var sources = new MaterialDocumentFields.Sources(new Dictionary<Guid, JsonElement>(),
            repo, new EmptyDocumentReader([]), new FakeRepo<QualityDocument>([]));

        Assert.Null(sources.FindCatalog(root.Id, default, draft: false, remaining: 3));
        Assert.Null(sources.FindCatalog(root.Id, new ScopeAncestry(null, null, construction), draft: false, remaining: 2));
        Assert.True(await sources.LoadMissingAsync(default));

        Assert.Equal(3, repo.FindCalls);
        Assert.NotNull(sources.LoadedObject(next.Id));
        Assert.Null(sources.LoadedObject(end.Id));
    }

    [Fact]
    public async Task IncompleteInheritanceIsDeferredOnlyWhilePrefetching()
    {
        var neutral = Guid.NewGuid();
        var row = Card(neutral, JsonDocument.Parse($$"""{"_baseRef":"{{Guid.NewGuid()}}","Артикул":"Муфта"}"""));
        var sources = new MaterialDocumentFields.Sources(new Dictionary<Guid, JsonElement>(),
            new FakeRepo<DomainObject>([]), new EmptyDocumentReader([]), new FakeRepo<QualityDocument>([]));

        var deferred = sources.EffectiveData(row, default, draft: false, rejectMalformed: true,
            out var complete, requireComplete: true);
        Assert.False(complete);
        Assert.Equal(JsonValueKind.Undefined, deferred.ValueKind);

        var preview = sources.EffectiveData(row, default, draft: false, rejectMalformed: true, out complete);
        Assert.False(complete);
        Assert.Equal("Муфта", preview.GetProperty("Артикул").GetString());

        Assert.False(await sources.LoadMissingAsync(default));
        var resolved = sources.EffectiveData(row, default, draft: false, rejectMalformed: true,
            out complete, requireComplete: true);
        Assert.True(complete);
        Assert.Equal("Муфта", resolved.GetProperty("Артикул").GetString());
    }

    [Theory]
    [InlineData(true, 4)]
    [InlineData(false, 5)]
    public async Task LateInheritedCatalogTailResumesUntilACycleOrMissingBase(bool cycle, int expectedReads)
    {
        var type = Guid.NewGuid();
        var middleId = Guid.NewGuid();
        var tailId = Guid.NewGuid();
        var selected = Card(type, JsonDocument.Parse("{}"));
        var inherited = Card(type, JsonDocument.Parse("{}"));
        var now = DateTimeOffset.UtcNow;
        var middle = DomainObject.Restore(middleId, type, null,
            JsonDocument.Parse($$"""{"_baseRef":"{{tailId}}"}"""), CatalogScope.System, null, now, now, null, null);
        var tail = DomainObject.Restore(tailId, type, null, JsonDocument.Parse($$"""
            {"_baseRef":"{{(cycle ? middleId : Guid.NewGuid())}}","$ref":"catalog","entryId":"{{inherited.Id}}"}
            """), CatalogScope.System, null, now, now, null, now);
        var root = Card(type, JsonDocument.Parse($$"""{"_baseRef":"{{middleId}}","entryId":"{{selected.Id}}"}"""));
        var repo = new FakeRepo<DomainObject>([root, middle, tail, selected, inherited]);
        var sources = new MaterialDocumentFields.Sources(new Dictionary<Guid, JsonElement>(),
            repo, new EmptyDocumentReader([]), new FakeRepo<QualityDocument>([]));

        Assert.Null(sources.FindCatalog(root.Id, default, draft: false, remaining: 2));
        Assert.True(await sources.LoadMissingAsync(default));

        var resolved = sources.ResolveCatalog(root.Id, default, draft: false, remaining: 2);
        Assert.NotNull(resolved);
        Assert.Equal(selected.Id, CatalogRefs.EntryId(resolved.Value.Data));
        Assert.NotNull(sources.LoadedObject(selected.Id));
        Assert.Null(sources.LoadedObject(inherited.Id));
        Assert.False(await sources.LoadMissingAsync(default));
        Assert.Equal(expectedReads, repo.FindCalls);
    }

    private static DomainObject Card(Guid type, JsonDocument data) =>
        DomainObject.Create(type, null, data, CatalogScope.System, null);

    private static JsonDocument CatalogReference(Guid id) =>
        JsonDocument.Parse($$"""{"$ref":"catalog","entryId":"{{id}}"}""");

    private sealed class CountedDocumentReader(DomainObject[] rows) : IDocumentReferenceSourceReader, IReadOnlyList<DomainObject>
    {
        public int Enumerations { get; private set; }
        public int Count => rows.Length;
        public DomainObject this[int index] => rows[index];
        public IEnumerator<DomainObject> GetEnumerator()
        {
            Enumerations++;
            return ((IEnumerable<DomainObject>)rows).GetEnumerator();
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        public Task<IReadOnlyList<DomainObject>> ReadDocumentReferenceSourcesAsync(Guid[] ids, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DomainObject>>([]);
        public Task<IReadOnlyList<DomainObject>> ReadIdentityImpactSourcesAsync(Guid[] materialTypes, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DomainObject>>(this);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SwitchingDocumentTypeKeepsSamePathRegardlessOfUnrelatedSourceOrder(bool unrelatedFirst)
    {
        var material = Material(TwoKeys);
        using var sourceSchema = JsonDocument.Parse($$"""
            {"fields":[{"key":"Материалы","type":"array","typeId":"{{material.Id}}"}]}
            """);
        using var actSchema = JsonDocument.Parse("""{"fields":[{"key":"Источник","type":"doc-ref"}]}""");
        var first = Type("First", sourceSchema);
        var second = Type("Second", sourceSchema);
        var actType = Type("Owner", actSchema);
        var set = Guid.NewGuid();
        using var identical = JsonDocument.Parse("""{"Материалы":[{"Наименование":"Муфта","Артикул":"м001"}]}""");
        using var unrelatedData = JsonDocument.Parse("""{"материалы":[{"Наименование":"Другая"}]}""");
        var oldSource = Document(first.Id, identical, set);
        var newSource = Document(second.Id, identical, set);
        var unrelated = Document(first.Id, unrelatedData, Guid.NewGuid());
        using var saved = Ref(oldSource.Id);
        using var draft = Ref(newSource.Id);
        var owner = Document(actType.Id, saved, set);
        DomainObject[] rows = unrelatedFirst ? [unrelated, owner, oldSource, newSource] : [owner, oldSource, newSource, unrelated];
        var link = MaterialQualityLink.Create(CatalogScope.Set, set, "муфта | м001", Guid.NewGuid());

        var result = await Preview([material, first, second, actType], [link], rows)
            .Handle(new(material.Id, material.Schema, [new(owner.Id, draft.RootElement)]), default);

        Assert.False(result.Changed);
        Assert.Equal(0, result.ConflictingLinks);
        Assert.Equal(0, result.LostLinks);

        static DocumentType Type(string name, JsonDocument schema) => DocumentType.Create(name, name,
            DocumentTypeKind.Document, null, schema, TypeOwner.Core, TypeVisibility.Shared);
        static DomainObject Document(Guid type, JsonDocument data, Guid set)
        {
            var row = DomainObject.Create(type, null, data, CatalogScope.Set, set);
            row.EnsureFacet();
            return row;
        }
        static JsonDocument Ref(Guid id) =>
            JsonDocument.Parse($$"""{"Источник":{"$ref":"instance","instanceId":"{{id}}"} }""");
    }

    [Theory]
    [InlineData("Материалы", "материалы")]
    [InlineData("материалы", "Материалы")]
    public async Task DraftRequisiteCaseChangeKeepsExistingCertificate(string before, string after)
    {
        var material = Material(TwoKeys);
        using var schema = JsonDocument.Parse($$"""
            {"fields":[{"key":"Материалы","type":"array","typeId":"{{material.Id}}"}]}
            """);
        var type = DocumentType.Create("Акт", "Act", DocumentTypeKind.Document, null, schema,
            TypeOwner.Core, TypeVisibility.Shared);
        using var stored = Data(before);
        using var draft = Data(after);
        var set = Guid.NewGuid();
        var document = DomainObject.Create(type.Id, null, stored, CatalogScope.Set, set);
        document.EnsureFacet();
        var link = MaterialQualityLink.Create(CatalogScope.Set, set, "муфта | м001", Guid.NewGuid());

        var preview = await Preview([material, type], [link], [document])
            .Handle(new(type.Id, schema, [new(document.Id, draft.RootElement)]), default);

        Assert.False(preview.Changed);
        Assert.Equal(0, preview.AffectedLinks);
        Assert.Equal(0, preview.LostLinks);

        static JsonDocument Data(string key) => JsonDocument.Parse($$"""
            {"{{key}}":[{"Наименование":"Муфта","Артикул":"м001"}]}
            """);
    }

    [Fact]
    public async Task RemainingRowWithoutIdentityStillLosesItsCertificate()
    {
        var material = Material(TwoKeys);
        using var schema = JsonDocument.Parse($$"""
            {"fields":[{"key":"Материалы","type":"array","typeId":"{{material.Id}}"}]}
            """);
        var type = DocumentType.Create("Акт", "Act", DocumentTypeKind.Document, null, schema,
            TypeOwner.Core, TypeVisibility.Shared);
        using var stored = JsonDocument.Parse("""
            {"Материалы":[{"Наименование":"Муфта"},{"Наименование":"Муфта"}]}
            """);
        using var draft = JsonDocument.Parse("""
            {"Материалы":[{"Наименование":"Муфта"},{"Примечание":"Строка на месте"}]}
            """);
        var set = Guid.NewGuid();
        var document = DomainObject.Create(type.Id, null, stored, CatalogScope.Set, set);
        document.EnsureFacet();
        var link = MaterialQualityLink.Create(CatalogScope.Set, set, "муфта | ", Guid.NewGuid());

        var preview = await Preview([material, type], [link], [document])
            .Handle(new(type.Id, schema, [new(document.Id, draft.RootElement)]), default);

        Assert.True(preview.Changed);
        Assert.Equal(1, preview.LostLinks);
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
        var handler = Preview([type, detail, document], [], []);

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
        var handler = Preview([type], [firstDoc, secondDoc], [first, second]);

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
        var handler = Preview([baseType, type, document], [link], [catalogRow, documentRow], bindings);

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
        var handler = Preview([type], [link], [row]);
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
        var handler = Preview([type], [local, global], [first, second]);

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
