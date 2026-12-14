using System.Text.Json;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.Generation;
using BHS.CRG.Application.Objects;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Objects;

namespace BHS.CRG.Application.QualityDocs;

/// <summary>Читает сохранённые реквизиты и фасеты документов, указанных целиком в ссылках.</summary>
public interface IDocumentReferenceSourceReader
{
    Task<IReadOnlyList<DomainObject>> ReadDocumentReferenceSourcesAsync(Guid[] ids, CancellationToken ct);
}

/// <summary>Сохранённые реквизиты документов текущего комплекта для расчёта прежнего и итогового
/// ключей. Поле читается из реквизитов, а документ целиком раскрывается вместе с данными плагинов.</summary>
internal static class MaterialDocumentFields
{
    public static async Task LoadSourcesAsync(Dictionary<Guid, DomainObject> objects,
        IReadOnlyDictionary<Guid, JsonElement> replacements, IRepository<DomainObject> objectRepo,
        IDocumentReferenceSourceReader documentReader, CancellationToken ct)
    {
        IReadOnlyList<DomainObject> pending = objects.Values.ToArray();
        var asked = objects.Keys.ToHashSet();
        var askedWhole = new HashSet<Guid>();
        for (var depth = 0; depth < RefReader.MaxReferenceDepth && pending.Count > 0; depth++)
        {
            var sources = pending.SelectMany(row => SourcesIn(row.Data.RootElement)
                .Concat(SourcesIn(row.Facet?.PluginData.RootElement ?? default))
                .Concat(SourcesIn(replacements.GetValueOrDefault(row.Id)))).ToArray();
            var wholeIds = sources.Where(source => source.Whole).Select(source => source.Id).Where(askedWhole.Add).ToArray();
            var wholeDocuments = wholeIds.Length == 0 ? [] : await documentReader.ReadDocumentReferenceSourcesAsync(wholeIds, ct);
            foreach (var target in wholeDocuments) asked.Add(target.Id);
            var ids = sources.Where(source => !source.Whole).Select(source => source.Id).Where(asked.Add).ToArray();
            var fieldDocuments = ids.Length == 0 ? [] : await objectRepo.FindAsync(row => ids.Contains(row.Id) && row.ScopeLevel == CatalogScope.Set, ct);
            pending = [.. wholeDocuments, .. fieldDocuments];
            foreach (var target in pending) objects[target.Id] = target;
        }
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

    public static JsonElement? ResolveInstance(JsonElement value, Guid? setId, IReadOnlyDictionary<Guid, DomainObject> objects,
        IReadOnlyDictionary<Guid, JsonElement>? replacements)
    {
        if (!RefReader.TryDocumentInstance(value, out var id)
            || SourceOf(id, setId, objects) is not { Facet: { } facet } source) return null;
        var data = replacements?.GetValueOrDefault(id, source.Data.RootElement) ?? source.Data.RootElement;
        var fields = new Dictionary<string, object?>(GenerationContext.FromJson(data, facet.PluginData.RootElement).Data);
        fields[TypeStamper.TypeIdKey] = source.CompositeTypeId;
        return JsonSerializer.SerializeToElement(fields);
    }

    private static DomainObject? SourceOf(Guid id, Guid? setId, IReadOnlyDictionary<Guid, DomainObject> objects) =>
        setId is not null && objects.TryGetValue(id, out var source) && source.ScopeLevel == CatalogScope.Set
            && source.ScopeId == setId ? source : null;

    private static IEnumerable<(Guid Id, bool Whole)> SourcesIn(JsonElement value)
    {
        if (RefReader.TryDocumentField(value, out var id, out _)) yield return (id, false);
        else if (RefReader.TryDocumentInstance(value, out id)) yield return (id, true);
        if (value.ValueKind == JsonValueKind.Object)
            foreach (var property in value.EnumerateObject())
                foreach (var source in SourcesIn(property.Value)) yield return source;
        if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray())
                foreach (var source in SourcesIn(item)) yield return source;
    }
}
