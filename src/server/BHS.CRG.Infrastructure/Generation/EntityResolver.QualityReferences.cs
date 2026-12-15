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
    private async Task<string?> ReadMaterialNameInDataAsync(Guid id, Guid typeId, JsonDocument ownData, ScopeChain scope,
        IReadOnlyDictionary<Guid, DocumentType> types, CancellationToken ct)
    {
        const string nameField = "Наименование";
        var data = await ResolveEntryDataAsync(ownData.RootElement, scope, [id], ct);
        var field = DocumentTypeSchemaReader.Field(typeId, nameField, types);
        if (field is { Computed: true } && !string.IsNullOrWhiteSpace(field.Expression))
        {
            data = await ResolveCatalogDataAsync(data, scope, refDepth: 1, nodeDepth: 1, allowInstanceRefs: true,
                entryProvenanceKey: null, finishDepthLimitedReferences: true, ct);
            data = ComputedFieldResolver.ResolveObject(WithTypeId(data, typeId), typeId, types, expressionEvaluator, [], path: "");
        }
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(nameField, out var name)) return null;
        if (name.ValueKind == JsonValueKind.Object)
            name = await ResolveCatalogDataAsync(name, scope, refDepth: 1, nodeDepth: 2, allowInstanceRefs: true,
                entryProvenanceKey: null, finishDepthLimitedReferences: true, ct);
        return name.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(name.GetString()) ? name.GetString() : null;
    }

    private async Task<JsonElement> ResolveCatalogDataAsync(JsonElement data, ScopeChain scope, int refDepth, int nodeDepth,
        bool allowInstanceRefs, string? entryProvenanceKey, bool finishDepthLimitedReferences, CancellationToken ct)
    {
        var resolved = await ResolveNode(data, scope, refDepth, nodeDepth, allowInstanceRefs, entryProvenanceKey, ct);
        // Реквизиты проходят резолвер до и после подстановок. Напрямую прочитанной карточке и карточке,
        // впервые пришедшей из CSV на последнем проходе, даём тот же повтор для ссылок за пределом глубины.
        return finishDepthLimitedReferences && HasDepthLimitedReference(resolved)
            ? await ResolveNode(resolved, scope, refDepth: 0, nodeDepth, allowInstanceRefs, entryProvenanceKey, ct)
            : resolved;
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

    public async Task<IReadOnlyDictionary<(int Slot, Guid Id), string>> ReadUniqueQualityReferenceNamesAsync(Guid setId,
        IReadOnlyDictionary<(int Slot, Guid Id), QualityReferenceInfo> references,
        IReadOnlyDictionary<int, HashSet<Guid>> catalogTypes, IReadOnlyList<DocumentType> types, CancellationToken ct)
    {
        var names = references.Select(pair => (pair.Key, Name: MatchKeyNormalizer.Normalize(pair.Value.EffectiveName)))
            .Where(pair => pair.Name.Length > 0).ToDictionary(pair => pair.Key, pair => pair.Name);
        if (names.Count == 0) return names;
        var requestedNames = names.Values.ToHashSet();
        var byId = types.ToDictionary(type => type.Id);
        var rootByType = types.ToDictionary(type => type.Id, type => RootOf(type.Id));
        var slots = names.Keys.Select(position => position.Slot).ToHashSet();
        var allowedBySlot = catalogTypes.Where(pair => slots.Contains(pair.Key)).ToDictionary(pair => pair.Key,
            pair => types.Where(type => pair.Value.Any(target =>
                DocumentTypeSchemaReader.IsSameOrDescendant(type.Id, target, byId))).Select(type => type.Id).ToHashSet());
        var fallbackRoots = names.Keys.Where(position => !allowedBySlot.ContainsKey(position.Slot))
            .Select(position => rootByType.GetValueOrDefault(references[position].TypeId)).ToHashSet();
        var family = allowedBySlot.Values.SelectMany(allowed => allowed)
            .Concat(rootByType.Where(pair => fallbackRoots.Contains(pair.Value)).Select(pair => pair.Key)).Distinct().ToArray();
        var scope = await ScopeChains.LoadAsync(db, setId, ct);
        var knownNames = references.DistinctBy(pair => pair.Key.Id)
            .ToDictionary(pair => pair.Key.Id, pair => pair.Value.EffectiveName);
        // Тёзки могут не фигурировать в ключах истории. Архивная карточка тоже могла дать прежнюю связь.
        var visible = await db.DomainObjects.AsNoTracking()
            .Where(row => row.Facet == null && family.Contains(row.CompositeTypeId)
                && (row.ScopeLevel == CatalogScope.System
                    || row.ScopeLevel == CatalogScope.Set && row.ScopeId == scope.SetId
                    || row.ScopeLevel == CatalogScope.Section && row.ScopeId == scope.SectionId
                    || row.ScopeLevel == CatalogScope.Construction && row.ScopeId == scope.ConstructionId))
            .Select(row => new { row.Id, row.CompositeTypeId, row.DisplayName,
                DataForName = string.IsNullOrWhiteSpace(row.DisplayName) ? row.Data : null }).ToListAsync(ct);
        var visibleNames = new List<(Guid Id, Guid CompositeTypeId, string Name)>();
        foreach (var row in visible)
        {
            var name = row.DisplayName;
            if (row.DataForName is { } data && !knownNames.TryGetValue(row.Id, out name))
                name = await ReadMaterialNameInDataAsync(row.Id, row.CompositeTypeId, data, scope, byId, ct);
            var normalized = MatchKeyNormalizer.Normalize(name);
            if (requestedNames.Contains(normalized)) visibleNames.Add((row.Id, row.CompositeTypeId, normalized));
        }
        var byName = visibleNames.ToLookup(row => row.Name);
        return names.Where(pair =>
        {
            var (slot, id) = pair.Key;
            var actualType = references[pair.Key].TypeId;
            var allowed = allowedBySlot.GetValueOrDefault(slot);
            if (allowed is not null && !allowed.Contains(actualType)) return false;
            var actualRoot = rootByType.GetValueOrDefault(actualType);
            var matches = byName[pair.Value].Where(row => allowed?.Contains(row.CompositeTypeId)
                    ?? rootByType[row.CompositeTypeId] == actualRoot)
                .Take(2).Select(row => row.Id).ToArray();
            return matches is [var match] && match == id;
        }).ToDictionary();

        Guid RootOf(Guid typeId)
        {
            var visited = new HashSet<Guid> { typeId };
            while (byId.GetValueOrDefault(typeId)?.ParentId is { } parent && byId.ContainsKey(parent) && visited.Add(parent))
                typeId = parent;
            return typeId;
        }
    }
}
