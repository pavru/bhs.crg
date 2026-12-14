using System.Text.Json;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Generation;
using BHS.CRG.Application.Objects;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Objects;

namespace BHS.CRG.Application.QualityDocs;

/// <summary>Читает сохранённые реквизиты и фасеты документов для проверки ключей сертификатов.</summary>
public interface IDocumentReferenceSourceReader
{
    Task<IReadOnlyList<DomainObject>> ReadDocumentReferenceSourcesAsync(Guid[] ids, CancellationToken ct);
}

/// <summary>Сохранённые источники ключей сертификатов. Поле документа читается из реквизитов,
/// а целый документ раскрывается вместе с данными плагинов.</summary>
internal static class MaterialDocumentFields
{
    public static async Task<IReadOnlyDictionary<Guid, QualityDocument>> LoadSourcesAsync(
        Dictionary<Guid, DomainObject> objects, Guid[] documentIds,
        IReadOnlyDictionary<Guid, JsonElement> replacements, IRepository<DomainObject> objectRepo,
        IDocumentReferenceSourceReader documentReader, IRepository<QualityDocument> qualityRepo, CancellationToken ct)
    {
        var documents = documentIds.Length == 0 ? [] : await documentReader.ReadDocumentReferenceSourcesAsync(documentIds, ct);
        foreach (var target in documents) objects[target.Id] = target;
        IReadOnlyList<DomainObject> pending = objects.Values.ToArray();
        IReadOnlyList<QualityDocument> pendingQuality = [];
        var qualitySources = new Dictionary<Guid, QualityDocument>();
        var asked = objects.Keys.ToHashSet();
        var askedWhole = documentIds.ToHashSet();
        // Между переходами по ссылкам может быть собственная цепочка базовых карточек.
        var maxHops = RefReader.MaxReferenceDepth * BaseRefReader.MaxDepth;
        for (var depth = 0; depth < maxHops && (pending.Count > 0 || pendingQuality.Count > 0); depth++)
        {
            var sources = pending.SelectMany(row => SourcesIn(row.Data.RootElement)
                .Concat(SourcesIn(row.Facet?.PluginData.RootElement ?? default))
                .Concat(SourcesIn(replacements.GetValueOrDefault(row.Id))))
                .Concat(pendingQuality.SelectMany(doc => SourcesIn(doc.Requisites.RootElement))).ToArray();
            var wholeIds = sources.Where(source => source.Whole).Select(source => source.Id).Where(askedWhole.Add).ToArray();
            var wholeDocuments = wholeIds.Length == 0 ? [] : await documentReader.ReadDocumentReferenceSourcesAsync(wholeIds, ct);
            var qualityIds = wholeIds.Except(wholeDocuments.Select(doc => doc.Id)).ToArray();
            pendingQuality = qualityIds.Length == 0 ? [] : await qualityRepo.FindAsync(doc => qualityIds.Contains(doc.Id), ct);
            foreach (var doc in pendingQuality) qualitySources[doc.Id] = doc;
            foreach (var target in wholeDocuments) asked.Add(target.Id);
            var ids = sources.Where(source => !source.Whole).Select(source => source.Id).Where(asked.Add).ToArray();
            var linked = ids.Length == 0 ? [] : await objectRepo.FindAsync(row => ids.Contains(row.Id), ct);
            pending = [.. wholeDocuments, .. linked];
            foreach (var target in pending) objects[target.Id] = target;
        }
        return qualitySources;
    }

    public static (JsonElement Value, int RefDepth) ResolveFields(JsonElement value, Guid? setId,
        IReadOnlyDictionary<Guid, DomainObject> objects, IReadOnlyDictionary<Guid, JsonElement>? replacements, int refDepth)
    {
        while (refDepth < RefReader.MaxReferenceDepth && RefReader.TryDocumentField(value, out var id, out var key)
            && SourceOf(id, setId, objects) is { } source)
        {
            refDepth++;
            var data = replacements?.GetValueOrDefault(id, source.Data.RootElement) ?? source.Data.RootElement;
            if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(key, out value)) return (default, refDepth);
        }
        return (value, refDepth);
    }

    public static JsonElement? ResolveInstance(Guid id, Guid? setId, IReadOnlyDictionary<Guid, DomainObject> objects,
        IReadOnlyDictionary<Guid, JsonElement>? replacements)
    {
        if (SourceOf(id, setId, objects) is not { Facet: { } facet } source) return null;
        var data = replacements?.GetValueOrDefault(id, source.Data.RootElement) ?? source.Data.RootElement;
        return Stamp(MergePluginData(data, facet.PluginData.RootElement), source.CompositeTypeId);
    }

    public static JsonElement MergePluginData(JsonElement data, JsonElement pluginData) =>
        JsonSerializer.SerializeToElement(GenerationContext.FromJson(data, pluginData).Data);

    public static JsonElement DocumentData(JsonElement data, JsonElement pluginData, JsonElement profiles)
    {
        var context = GenerationContext.FromJson(data, pluginData);
        context.Set(LevelProfiles.ContextKey, profiles.ValueKind == JsonValueKind.Undefined ? null : profiles);
        return JsonSerializer.SerializeToElement(context.Data);
    }

    public static JsonElement Stamp(JsonElement data, Guid typeId)
    {
        if (data.ValueKind != JsonValueKind.Object) return data;
        var fields = new Dictionary<string, JsonElement>();
        foreach (var property in data.EnumerateObject()) fields[property.Name] = property.Value;
        fields[TypeStamper.TypeIdKey] = JsonSerializer.SerializeToElement(typeId);
        return JsonSerializer.SerializeToElement(fields);
    }

    private static DomainObject? SourceOf(Guid id, Guid? setId, IReadOnlyDictionary<Guid, DomainObject> objects) =>
        setId is not null && objects.TryGetValue(id, out var source) && source.ScopeLevel == CatalogScope.Set
            && source.ScopeId == setId ? source : null;

    private static IEnumerable<(Guid Id, bool Whole)> SourcesIn(JsonElement value)
    {
        if (BaseRefReader.GetBaseRefId(value) is { } baseId) yield return (baseId, false);
        if (CatalogRefs.EntryId(value) is { } entry) yield return (entry, false);
        else if (RefReader.TryDocumentField(value, out var id, out _)) yield return (id, false);
        else if (RefReader.TryDocumentInstance(value, out var instanceId)) yield return (instanceId, true);
        if (value.ValueKind == JsonValueKind.Object)
            foreach (var property in value.EnumerateObject())
                foreach (var source in SourcesIn(property.Value)) yield return source;
        if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray())
                foreach (var source in SourcesIn(item)) yield return source;
    }
}
