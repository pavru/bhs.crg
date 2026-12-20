using System.Text.Json;
using BHS.CRG.Application.Generation;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Infrastructure.Common;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Infrastructure.Generation;

public partial class EntityResolver
{
    private async Task<(ResolvedEntryData Entry, Guid TypeId)> ReadCatalogEntryAsync(Guid id, ReferenceContext references,
        CancellationToken ct)
    {
        if (references.CatalogEntries.TryGetValue(id, out var entry)) return entry;

        // Кэшируем карточку до раскрытия вложенных ссылок. Глубина и допустимость ссылок на документ
        // по-прежнему зависят от местоположения каждого вхождения в контексте.
        var row = await db.DomainObjects.AsNoTracking().Where(o => o.Id == id)
            .Select(o => new { o.Data, o.CompositeTypeId }).FirstOrDefaultAsync(ct);
        entry = row is null ? default
            : (await ResolveEntryDataAsync(id, row.Data.RootElement, references.Scope, [id], ct), row.CompositeTypeId);
        references.CatalogEntries.Add(id, entry);
        return entry;
    }

    public async Task<IReadOnlyDictionary<Guid, QualityReferenceInfo>> ReadQualityReferencesAsync(Guid setId, Guid[] ids,
        IReadOnlyDictionary<Guid, DocumentType> types, CancellationToken ct)
    {
        var scope = await ScopeChains.LoadAsync(db, setId, ct);
        var rows = await db.DomainObjects.AsNoTracking().Where(row => ids.Contains(row.Id) && row.Facet == null)
            .Select(row => new { row.Id, row.CompositeTypeId, row.DisplayName, row.ScopeLevel, row.ScopeId,
                DataForName = string.IsNullOrWhiteSpace(row.DisplayName) ? row.Data : null }).ToListAsync(ct);
        var references = new ReferenceContext(scope, new(() => Task.FromResult(new Dictionary<Guid, DocumentType>(types))), null);
        var result = new Dictionary<Guid, QualityReferenceInfo>();
        foreach (var row in rows.Where(row => scope.Contains(row.ScopeLevel, row.ScopeId)))
        {
            var displayName = string.IsNullOrWhiteSpace(row.DisplayName) ? null : row.DisplayName;
            var nameInData = displayName is null && row.DataForName is { } data
                ? await ReadMaterialNameInDataAsync(row.Id, row.CompositeTypeId, data, references, types, ct) : null;
            result.Add(row.Id, new(row.CompositeTypeId, displayName, nameInData));
        }
        return result;
    }

    private async Task<string?> ReadMaterialNameInDataAsync(Guid id, Guid typeId, JsonDocument ownData,
        ReferenceContext references, IReadOnlyDictionary<Guid, DocumentType> types, CancellationToken ct)
    {
        const string nameField = "Наименование";
        var entry = await ResolveEntryDataAsync(id, ownData.RootElement, references.Scope, [id], ct);
        if (entry.InvalidCatalogId is not null || entry.Data.ValueKind != JsonValueKind.Object) return null;
        var data = entry.Data;

        var field = DocumentTypeSchemaReader.Field(typeId, nameField, types);
        if (field is { Computed: true } && !string.IsNullOrWhiteSpace(field.Expression))
        {
            data = await ResolveMaterialNameRefsAsync(data, references, nodeDepth: 1, ct);
            data = ComputedFieldResolver.ResolveObject(WithTypeId(data, typeId), typeId, types, expressionEvaluator, [], path: "");
        }
        if (!data.TryGetProperty(nameField, out var name)) return null;
        if (name.ValueKind == JsonValueKind.Object)
            name = await ResolveMaterialNameRefsAsync(name, references, nodeDepth: 2, ct);
        return name.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(name.GetString()) ? name.GetString() : null;
    }

    private async Task<JsonElement> ResolveMaterialNameRefsAsync(JsonElement data, ReferenceContext references,
        int nodeDepth, CancellationToken ct)
    {
        var resolved = await ResolveNode(data, references, refDepth: 1, nodeDepth, allowInstanceRefs: true, ct);
        return HasDepthLimitedReference(resolved)
            ? await ResolveNode(resolved, references, refDepth: 0, nodeDepth, allowInstanceRefs: true, ct) : resolved;
    }

    private static bool HasDepthLimitedReference(JsonElement data) => data.ValueKind switch
    {
        JsonValueKind.Object => data.TryGetProperty("$ref", out _)
            ? data.TryGetProperty(RefUnresolved.Key, out var reason) && reason.ValueKind == JsonValueKind.String
                && reason.GetString() == RefUnresolved.DepthLimit
            : data.EnumerateObject().Any(property => HasDepthLimitedReference(property.Value)),
        JsonValueKind.Array => data.EnumerateArray().Any(HasDepthLimitedReference),
        _ => false,
    };
}
