using System.Text.Json;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.Objects;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Objects;

namespace BHS.CRG.Application.QualityDocs;

/// <summary>Поля документов-источников для расчёта прежнего и итогового ключей. Как при генерации,
/// ссылка читает сохранённое поле в том же комплекте, без подстановки источников самого документа.</summary>
internal static class MaterialDocumentFields
{
    public static async Task LoadSourcesAsync(Dictionary<Guid, DomainObject> objects,
        IReadOnlyDictionary<Guid, JsonElement> replacements, IRepository<DomainObject> objectRepo, CancellationToken ct)
    {
        IReadOnlyList<DomainObject> pending = objects.Values.ToArray();
        var asked = objects.Keys.ToHashSet();
        for (var depth = 0; depth < RefReader.MaxReferenceDepth && pending.Count > 0; depth++)
        {
            var ids = pending.SelectMany(row => SourcesIn(row.Data.RootElement)
                .Concat(SourcesIn(replacements.GetValueOrDefault(row.Id)))).Where(asked.Add).ToArray();
            if (ids.Length == 0) break;
            pending = await objectRepo.FindAsync(row => ids.Contains(row.Id) && row.ScopeLevel == CatalogScope.Set, ct);
            foreach (var target in pending) objects.Add(target.Id, target);
        }
    }

    public static JsonElement Resolve(JsonElement value, Guid? setId, IReadOnlyDictionary<Guid, DomainObject> objects,
        IReadOnlyDictionary<Guid, JsonElement>? replacements)
    {
        if (setId is null) return value;
        for (var depth = 0; depth < RefReader.MaxReferenceDepth
            && RefReader.TryDocumentField(value, out var id, out var key); depth++)
        {
            if (!objects.TryGetValue(id, out var source) || source.ScopeLevel != CatalogScope.Set || source.ScopeId != setId)
                break;
            var data = replacements?.GetValueOrDefault(id, source.Data.RootElement) ?? source.Data.RootElement;
            if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(key, out value)) return default;
        }
        return value;
    }

    private static IEnumerable<Guid> SourcesIn(JsonElement value)
    {
        if (RefReader.TryDocumentField(value, out var id, out _)) yield return id;
        if (value.ValueKind == JsonValueKind.Object)
            foreach (var property in value.EnumerateObject())
                foreach (var source in SourcesIn(property.Value)) yield return source;
        if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray())
                foreach (var source in SourcesIn(item)) yield return source;
    }
}
