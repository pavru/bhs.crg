using BHS.CRG.Application.Generation;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Infrastructure.Common;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Infrastructure.Generation;

public partial class EntityResolver
{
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
        var declaredRoots = catalogTypes.ToDictionary(pair => pair.Key,
            pair => pair.Value.Select(id => rootByType.GetValueOrDefault(id)).ToHashSet());
        var slots = names.Keys.Select(position => position.Slot).ToHashSet();
        var roots = names.Keys.Select(position => rootByType.GetValueOrDefault(references[position].TypeId))
            .Concat(declaredRoots.Where(pair => slots.Contains(pair.Key)).SelectMany(pair => pair.Value)).ToHashSet();
        var family = rootByType.Where(pair => roots.Contains(pair.Value)).Select(pair => pair.Key).ToArray();
        var scope = await ScopeChains.LoadAsync(db, setId, ct);
        // Тёзки могут не фигурировать в ключах истории. Архивная карточка тоже могла дать прежнюю связь.
        var visible = await db.DomainObjects.AsNoTracking()
            .Where(row => row.Facet == null && family.Contains(row.CompositeTypeId)
                && (row.ScopeLevel == CatalogScope.System
                    || row.ScopeLevel == CatalogScope.Set && row.ScopeId == scope.SetId
                    || row.ScopeLevel == CatalogScope.Section && row.ScopeId == scope.SectionId
                    || row.ScopeLevel == CatalogScope.Construction && row.ScopeId == scope.ConstructionId))
            .Select(row => new { row.Id, row.CompositeTypeId, row.DisplayName }).ToListAsync(ct);
        var byName = visible.Select(row => (row.Id, Root: rootByType[row.CompositeTypeId], Name: MatchKeyNormalizer.Normalize(row.DisplayName)))
            .Where(row => requestedNames.Contains(row.Name)).ToLookup(row => row.Name);
        return names.Where(pair =>
        {
            var (slot, id) = pair.Key;
            var actualRoot = rootByType.GetValueOrDefault(references[pair.Key].TypeId);
            var allowedRoots = declaredRoots.GetValueOrDefault(slot);
            // Состав каталога для этого слота задан схемами. Соседние строки запроса его не меняют.
            if (allowedRoots is not null && !allowedRoots.Contains(actualRoot)) return false;
            var matches = byName[pair.Value].Where(row => allowedRoots?.Contains(row.Root) ?? row.Root == actualRoot)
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
