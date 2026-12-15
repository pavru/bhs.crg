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
    private async Task<string?> ReadMaterialNameInDataAsync(Guid id, ScopeChain scope, CancellationToken ct)
    {
        var data = await ResolveEntryByIdAsync(id, scope, [], ct);
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("Наименование", out var name)) return null;
        if (name.ValueKind == JsonValueKind.Object)
            name = await ResolveNode(name, scope, refDepth: 1, nodeDepth: 2, allowInstanceRefs: true, entryProvenanceKey: null, ct);
        return name.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(name.GetString()) ? name.GetString() : null;
    }

    public async Task<IReadOnlyDictionary<(int Slot, Guid Id), string>> ReadUniqueQualityReferenceNamesAsync(Guid setId,
        IReadOnlyDictionary<(int Slot, Guid Id), QualityReferenceInfo> references,
        IReadOnlyDictionary<int, HashSet<Guid>> catalogTypes, IReadOnlyList<DocumentType> types, CancellationToken ct)
    {
        var names = references.Select(pair => (pair.Key, Name: MatchKeyNormalizer.Normalize(pair.Value.DisplayName)))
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
        // Тёзки могут не фигурировать в ключах истории. Архивная карточка тоже могла дать прежнюю связь.
        var visible = await db.DomainObjects.AsNoTracking()
            .Where(row => row.Facet == null && family.Contains(row.CompositeTypeId)
                && (row.ScopeLevel == CatalogScope.System
                    || row.ScopeLevel == CatalogScope.Set && row.ScopeId == scope.SetId
                    || row.ScopeLevel == CatalogScope.Section && row.ScopeId == scope.SectionId
                    || row.ScopeLevel == CatalogScope.Construction && row.ScopeId == scope.ConstructionId))
            .Select(row => new { row.Id, row.CompositeTypeId, row.DisplayName }).ToListAsync(ct);
        var byName = visible.Select(row => (row.Id, row.CompositeTypeId, Name: MatchKeyNormalizer.Normalize(row.DisplayName)))
            .Where(row => requestedNames.Contains(row.Name)).ToLookup(row => row.Name);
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
