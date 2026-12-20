using System.Text.Json;
using BHS.CRG.Application.Generation;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Catalog;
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

    public async Task<IReadOnlyDictionary<(int Slot, Guid Id), IReadOnlySet<string>>> ReadUniqueQualityReferenceNamesAsync(Guid setId,
        IReadOnlyDictionary<(int Slot, Guid Id), QualityReferenceInfo> references,
        IReadOnlyDictionary<int, HashSet<Guid>> catalogTypes, IReadOnlyList<DocumentType> types, CancellationToken ct)
    {
        if (references.Count == 0) return new Dictionary<(int Slot, Guid Id), IReadOnlySet<string>>();
        var byId = types.ToDictionary(type => type.Id);
        var rootByType = types.ToDictionary(type => type.Id, type => ReferenceTypeRoot(type.Id, byId));
        var slots = references.Keys.Select(position => position.Slot).ToHashSet();
        var allowedBySlot = catalogTypes.Where(pair => slots.Contains(pair.Key)).ToDictionary(pair => pair.Key,
            pair => types.Where(type => pair.Value.Any(target =>
                DocumentTypeSchemaReader.IsSameOrDescendant(type.Id, target, byId))).Select(type => type.Id).ToHashSet());
        var fallbackRoots = references.Keys.Where(position => !allowedBySlot.ContainsKey(position.Slot))
            .Select(position => rootByType.GetValueOrDefault(references[position].TypeId)).ToHashSet();
        var family = allowedBySlot.Values.SelectMany(allowed => allowed)
            .Concat(rootByType.Where(pair => fallbackRoots.Contains(pair.Value)).Select(pair => pair.Key)).Distinct().ToArray();
        var scope = await ScopeChains.LoadAsync(db, setId, ct);
        var readContext = new ReferenceContext(scope, new(() => Task.FromResult(byId)), null);
        var knownNames = references.DistinctBy(pair => pair.Key.Id)
            .ToDictionary(pair => pair.Key.Id, pair => pair.Value.EffectiveName);
        // Архивная карточка тоже могла дать прежнюю связь и учитывается при проверке тёзок.
        var visible = await db.DomainObjects.AsNoTracking()
            .Where(row => row.Facet == null && family.Contains(row.CompositeTypeId)
                && (row.ScopeLevel == CatalogScope.System
                    || row.ScopeLevel == CatalogScope.Set && row.ScopeId == scope.SetId
                    || row.ScopeLevel == CatalogScope.Section && row.ScopeId == scope.SectionId
                    || row.ScopeLevel == CatalogScope.Construction && row.ScopeId == scope.ConstructionId))
            .Select(row => new { row.Id, row.CompositeTypeId, row.DisplayName, row.Aliases,
                DataForName = string.IsNullOrWhiteSpace(row.DisplayName) ? row.Data : null }).ToListAsync(ct);
        var requestedNames = knownNames.Values.Concat(visible.Where(row => knownNames.ContainsKey(row.Id))
                .SelectMany(row => row.Aliases))
            .Select(MatchKeyNormalizer.Normalize).Where(name => name.Length > 0).ToHashSet();
        if (requestedNames.Count == 0) return new Dictionary<(int Slot, Guid Id), IReadOnlySet<string>>();
        var visibleNames = new List<(Guid Id, Guid CompositeTypeId, string Name)>();
        foreach (var row in visible)
        {
            var name = row.DisplayName;
            if (row.DataForName is { } data && !knownNames.TryGetValue(row.Id, out name))
                name = await ReadMaterialNameInDataAsync(row.Id, row.CompositeTypeId, data, readContext, byId, ct);
            foreach (var normalized in row.Aliases.Select(MatchKeyNormalizer.Normalize)
                .Append(MatchKeyNormalizer.Normalize(name)).Where(requestedNames.Contains).Distinct())
                visibleNames.Add((row.Id, row.CompositeTypeId, normalized));
        }
        return KeepUniqueReferenceNames(visibleNames, references, allowedBySlot, rootByType);
    }

    private static IReadOnlyDictionary<(int Slot, Guid Id), IReadOnlySet<string>> KeepUniqueReferenceNames(
        List<(Guid Id, Guid CompositeTypeId, string Name)> visibleNames,
        IReadOnlyDictionary<(int Slot, Guid Id), QualityReferenceInfo> references,
        IReadOnlyDictionary<int, HashSet<Guid>> allowedBySlot, IReadOnlyDictionary<Guid, Guid> rootByType)
    {
        var result = new Dictionary<(int Slot, Guid Id), IReadOnlySet<string>>();
        var byName = visibleNames.ToLookup(row => row.Name);
        var byCard = visibleNames.ToLookup(row => row.Id);
        foreach (var (position, reference) in references)
        {
            var allowed = allowedBySlot.GetValueOrDefault(position.Slot);
            if (allowed is not null && !allowed.Contains(reference.TypeId)) continue;
            var root = rootByType.GetValueOrDefault(reference.TypeId);
            var unique = byCard[position.Id].Select(row => row.Name).Where(name => !byName[name].Any(row =>
                row.Id != position.Id && (allowed?.Contains(row.CompositeTypeId)
                    ?? rootByType[row.CompositeTypeId] == root))).ToHashSet();
            if (unique.Count > 0) result.Add(position, unique);
        }
        return result;
    }

    private static Guid ReferenceTypeRoot(Guid typeId, IReadOnlyDictionary<Guid, DocumentType> byId)
    {
        var visited = new HashSet<Guid> { typeId };
        while (byId.GetValueOrDefault(typeId)?.ParentId is { } parent && byId.ContainsKey(parent) && visited.Add(parent))
            typeId = parent;
        return typeId;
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
