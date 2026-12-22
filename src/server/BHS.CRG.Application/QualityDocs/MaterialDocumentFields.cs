using System.Text.Json;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Generation;
using BHS.CRG.Application.Objects;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Objects;

namespace BHS.CRG.Application.QualityDocs;

/// <summary>Сохранённые источники и замены реквизитов для внутреннего предпросчёта ключей.</summary>
internal sealed class MaterialDocumentFields(
    IReadOnlyDictionary<Guid, DomainObject> objects,
    IReadOnlyDictionary<Guid, QualityDocument> library,
    IReadOnlyDictionary<Guid, JsonElement>? replacements)
{
    // Сохранённые ссылки проходят начальное раскрытие и повторные проходы перед подбором.
    public const int MaxPreparedReferenceDepth = (1 + RefReader.QualityInputReferencePasses) * RefReader.MaxReferenceDepth;

    public static async Task<(Dictionary<Guid, DomainObject> Objects, Dictionary<Guid, QualityDocument> Library)> LoadAsync(
        IEnumerable<DomainObject> rows, IReadOnlyDictionary<Guid, JsonElement> replacements,
        IRepository<DomainObject> objectRepo, IDocumentReferenceSourceReader documentReader,
        IRepository<QualityDocument> qualityRepo, CancellationToken ct)
    {
        var objects = rows.DistinctBy(row => row.Id).ToDictionary(row => row.Id);
        var library = new Dictionary<Guid, QualityDocument>();
        IReadOnlyList<DomainObject> pending = objects.Values.ToArray();
        IReadOnlyList<QualityDocument> pendingLibrary = [];
        var asked = objects.Keys.ToHashSet();
        var askedWhole = objects.Values.Where(row => row.Facet is not null).Select(row => row.Id).ToHashSet();

        while (pending.Count > 0 || pendingLibrary.Count > 0)
        {
            var sources = pending.SelectMany(row => SourcesIn(row.Data.RootElement)
                    .Concat(SourcesIn(row.Facet?.PluginData.RootElement ?? default))
                    .Concat(SourcesIn(replacements.GetValueOrDefault(row.Id))))
                .Concat(pendingLibrary.SelectMany(doc => SourcesIn(doc.Requisites.RootElement))).ToArray();
            var wholeIds = sources.Where(source => source.Whole).Select(source => source.Id).Where(askedWhole.Add).ToArray();
            var documents = wholeIds.Length == 0 ? [] : await documentReader.ReadDocumentReferenceSourcesAsync(wholeIds, ct);
            var libraryIds = wholeIds.Except(documents.Select(doc => doc.Id)).ToArray();
            pendingLibrary = libraryIds.Length == 0 ? [] : await qualityRepo.FindAsync(doc => libraryIds.Contains(doc.Id), ct);
            foreach (var doc in pendingLibrary) library[doc.Id] = doc;
            foreach (var doc in documents) asked.Add(doc.Id);
            var ids = sources.Where(source => !source.Whole).Select(source => source.Id).Where(asked.Add).ToArray();
            var linked = ids.Length == 0 ? [] : await objectRepo.FindAsync(row => ids.Contains(row.Id), ct);
            pending = [.. documents, .. linked];
            foreach (var row in pending) objects[row.Id] = row;
        }
        return (objects, library);
    }

    public JsonElement EffectiveData(DomainObject row, ScopeAncestry scope, bool rejectMalformed = false)
    {
        var own = DataOf(row);
        if (own.ValueKind != JsonValueKind.Object || BaseRefReader.GetBaseRefId(own) is null) return own;
        var data = new List<JsonElement>();
        var seen = new HashSet<Guid>();
        while (seen.Add(row.Id))
        {
            var value = DataOf(row);
            if (rejectMalformed && value.ValueKind != JsonValueKind.Object) return default;
            data.Add(value);
            if (BaseRefReader.GetBaseRefId(value) is not { } id || !objects.TryGetValue(id, out var parent)
                || !Contains(scope, parent.ScopeLevel, parent.ScopeId)) break;
            row = parent;
        }
        data.Reverse();
        return data.Aggregate(BaseRefReader.MergeObjects);
    }

    public JsonElement Profiles(ScopeAncestry scope, (CatalogScope Level, string Key, Guid? TypeId)[] types,
        ILookup<(CatalogScope Level, Guid? ScopeId, Guid TypeId), DomainObject> profiles)
    {
        var fields = new Dictionary<string, JsonElement>();
        foreach (var (level, key, typeId) in types)
        {
            var owner = ContainerId(scope, level);
            var row = owner is not null && typeId is { } id ? profiles[(level, owner, id)].FirstOrDefault() : null;
            var value = row is null ? default : EffectiveData(row, scope);
            fields[key] = value.ValueKind == JsonValueKind.Object ? value : EmptyObject;
        }
        return JsonSerializer.SerializeToElement(fields);
    }

    public static GenerationContext DocumentContext(JsonElement data, JsonElement plugin, IEqualityComparer<string> comparer,
        Dictionary<string, string>? externalKeys = null)
    {
        var context = GenerationContext.FromRequisites(data, comparer);
        if (plugin.ValueKind == JsonValueKind.Object)
            foreach (var property in plugin.EnumerateObject())
            {
                context.SetExternalValue(property.Name, property.Value);
                if (externalKeys is not null) externalKeys[property.Name] = property.Name;
            }
        return context;
    }

    public ResolvedValue ResolveValue(JsonElement value, ScopeAncestry scope,
        Func<Guid, GenerationContext.SchemaKeyComparer> comparer, int refDepth, int? instancePass, string catalogMarker)
    {
        (Guid TypeId, Guid Id)? provenance = null;
        int? catalogPass = null;
        DocumentSource? source = null;
        while (refDepth < MaxPreparedReferenceDepth)
        {
            var beforeFields = refDepth;
            (value, refDepth) = ResolveFields(value, scope, refDepth);
            if (refDepth != beforeFields && (refDepth - 1) / RefReader.MaxReferenceDepth != catalogPass)
                provenance = null;
            if (refDepth >= MaxPreparedReferenceDepth) break;
            var pass = refDepth / RefReader.MaxReferenceDepth;
            if (CatalogRefs.EntryId(value) is { } entryId && ResolveCatalog(entryId, scope) is { } catalog)
            {
                // Повторный проход ставит тип и UUID первой карточки, раскрытой в этом проходе.
                if (catalogPass != pass)
                {
                    catalogPass = pass;
                    provenance = (catalog.TypeId, entryId);
                }
                value = catalog.Data;
                refDepth++;
                continue;
            }
            if (!RefReader.TryDocumentInstance(value, out var documentId)) break;
            if (instancePass == pass)
            {
                value = RefReader.StripRef(value);
                refDepth = (pass + 1) * RefReader.MaxReferenceDepth;
            }
            else if (ResolveInstance(documentId, scope, comparer) is { } instance)
            {
                if (catalogPass != pass) provenance = null;
                instancePass = pass;
                (value, source) = instance;
                refDepth++;
                if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("$ref", out _))
                {
                    // Генерация раскрывает поля документа в этом проходе, а ссылку на его корне — в следующем.
                    refDepth = (pass + 1) * RefReader.MaxReferenceDepth;
                    source = null;
                    continue;
                }
            }
            break;
        }
        if (provenance is { } resolved) value = Stamp(value, resolved.TypeId, (catalogMarker, resolved.Id));
        return new(value, refDepth, instancePass, source);
    }

    public readonly record struct ResolvedValue(JsonElement Value, int RefDepth, int? InstancePass, DocumentSource? Source);

    private (JsonElement Value, int RefDepth) ResolveFields(JsonElement value, ScopeAncestry scope, int refDepth)
    {
        while (refDepth < MaxPreparedReferenceDepth && RefReader.TryDocumentField(value, out var id, out var key)
            && SetSource(id, scope) is { } source)
        {
            var data = DataOf(source);
            if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(key, out var field)) break;
            refDepth++;
            value = field;
        }
        return (value, refDepth);
    }

    private (JsonElement Data, Guid TypeId)? ResolveCatalog(Guid id, ScopeAncestry scope)
    {
        if (!objects.TryGetValue(id, out var entry)) return null;
        var data = EffectiveData(entry, scope, rejectMalformed: true);
        return data.ValueKind == JsonValueKind.Object ? (data, entry.CompositeTypeId) : null;
    }

    private (JsonElement Data, DocumentSource? Source)? ResolveInstance(Guid id, ScopeAncestry scope,
        Func<Guid, GenerationContext.SchemaKeyComparer> comparer)
    {
        if (scope.SetId is null) return null;
        if (SetSource(id, scope) is { Facet: { } facet } source)
        {
            var data = DataOf(source);
            if (data.ValueKind != JsonValueKind.Object) return null;
            var keyComparer = comparer(source.CompositeTypeId);
            var external = new Dictionary<string, string>(keyComparer);
            var context = DocumentContext(data, facet.PluginData.RootElement, keyComparer, external);
            var fieldKeys = context.Data.Keys.ToDictionary(key => key,
                key => context.RequisiteKey(key) ?? external.GetValueOrDefault(key, key), StringComparer.Ordinal);
            return (Stamp(JsonSerializer.SerializeToElement(context.Data), source.CompositeTypeId),
                new DocumentSource(source.CompositeTypeId, fieldKeys));
        }
        return library.TryGetValue(id, out var doc) && Contains(scope, doc.Scope, doc.ScopeId)
            ? (QualityDocShape.Build(doc.Requisites.RootElement, doc.DisplayName, doc.DocumentTypeId,
                doc.ScanBlobPath, doc.ScanFileName, doc.ScanMimeType), null)
            : null;
    }

    public sealed record DocumentSource(Guid TypeId, IReadOnlyDictionary<string, string> FieldKeys);

    private static readonly JsonElement EmptyObject = JsonSerializer.SerializeToElement(new Dictionary<string, object>());

    private DomainObject? SetSource(Guid id, ScopeAncestry scope) =>
        scope.SetId is { } set && objects.TryGetValue(id, out var row)
            && row.ScopeLevel == CatalogScope.Set && row.ScopeId == set ? row : null;

    private JsonElement DataOf(DomainObject row) =>
        replacements?.GetValueOrDefault(row.Id, row.Data.RootElement) ?? row.Data.RootElement;

    private static JsonElement Stamp(JsonElement data, Guid type, (string Key, Guid Id)? reference = null)
    {
        if (data.ValueKind != JsonValueKind.Object) return data;
        var fields = new Dictionary<string, JsonElement>();
        foreach (var property in data.EnumerateObject()) fields[property.Name] = property.Value;
        fields[TypeStamper.TypeIdKey] = JsonSerializer.SerializeToElement(type);
        if (reference is { } catalog) fields[catalog.Key] = JsonSerializer.SerializeToElement(catalog.Id);
        return JsonSerializer.SerializeToElement(fields);
    }

    private static bool Contains(ScopeAncestry scope, CatalogScope level, Guid? id) =>
        level == CatalogScope.System || id is not null && ContainerId(scope, level) == id;

    private static Guid? ContainerId(ScopeAncestry scope, CatalogScope level) => level switch
    {
        CatalogScope.Construction => scope.ConstructionId,
        CatalogScope.Section => scope.SectionId,
        CatalogScope.Set => scope.SetId,
        _ => null,
    };

    private static IEnumerable<(Guid Id, bool Whole)> SourcesIn(JsonElement value)
    {
        if (BaseRefReader.GetBaseRefId(value) is { } baseId) yield return (baseId, false);
        if (CatalogRefs.EntryId(value) is { } entryId) yield return (entryId, false);
        else if (RefReader.TryDocumentField(value, out var sourceId, out _)) yield return (sourceId, false);
        else if (RefReader.TryDocumentInstance(value, out var documentId)) yield return (documentId, true);
        if (value.ValueKind == JsonValueKind.Object)
            foreach (var property in value.EnumerateObject())
                foreach (var source in SourcesIn(property.Value)) yield return source;
        if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray())
                foreach (var source in SourcesIn(item)) yield return source;
    }
}
