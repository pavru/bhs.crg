using BHS.CRG.Application.Backup;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Common;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Infrastructure.Backup;

public partial class BackupService
{
    private async Task<BackupNomenclatureGroups> ExportNomenclatureGroupsAsync(CancellationToken ct) =>
        new(await db.NomenclatureGroups.OrderBy(x => x.Id)
                .Select(x => new BackupNomenclatureGroup(x.Id, x.Name, x.ParentId, x.Archived)).ToArrayAsync(ct),
            await db.NomenclatureGroupSets.OrderBy(x => x.PositionId)
                .Select(x => new BackupNomenclatureGroupSet(x.PositionId)).ToArrayAsync(ct),
            await db.NomenclatureGroupMemberships.OrderBy(x => x.PositionId).ThenBy(x => x.GroupId)
                .Select(x => new BackupNomenclatureMembership(x.PositionId, x.GroupId)).ToArrayAsync(ct));

    private async Task RestoreNomenclatureGroupsAsync(BackupNomenclatureGroups section, RestoreStats stats, CancellationToken ct)
    {
        var groups = ValidateNomenclatureTree(section.Groups);
        var positionIds = section.Sets.Select(set => set.PositionId).ToHashSet();
        if (positionIds.Count != section.Sets.Length || positionIds.Contains(Guid.Empty)
            || section.Memberships.Distinct().Count() != section.Memberships.Length
            || section.Memberships.Any(pair => !positionIds.Contains(pair.PositionId)))
            throw new ConflictException("Копия содержит несогласованные наборы назначений номенклатуры.");
        EnsureNomenclatureGroupsActive(groups, section.Memberships);

        var validPositions = await db.DomainObjects.CountAsync(card =>
            positionIds.Contains(card.Id) && card.ScopeLevel == CatalogScope.System && card.Facet == null, ct);
        if (validPositions != positionIds.Count)
            throw new ConflictException("Копия содержит назначения на отсутствующие или несистемные карточки.");

        var current = await db.NomenclatureGroups.ToDictionaryAsync(x => x.Id, ct);
        var merged = ValidateNomenclatureTree(groups.Values.Concat(current.Values.Where(x => !groups.ContainsKey(x.Id))
            .Select(x => new BackupNomenclatureGroup(x.Id, x.Name, x.ParentId, x.Archived))));
        var existingPairs = await db.NomenclatureGroupMemberships
            .Select(x => new BackupNomenclatureMembership(x.PositionId, x.GroupId)).ToHashSetAsync(ct);
        EnsureNomenclatureGroupsActive(merged, existingPairs);

        var added = section.Memberships.Where(pair => !existingPairs.Contains(pair)).ToArray();
        var changedSets = added.Select(pair => pair.PositionId).ToHashSet();
        var sets = await db.NomenclatureGroupSets.Where(x => positionIds.Contains(x.PositionId))
            .ToDictionaryAsync(x => x.PositionId, ct);
        foreach (var id in positionIds)
        {
            if (!sets.TryGetValue(id, out var set))
                db.NomenclatureGroupSets.Add(NomenclatureGroupSet.Create(id));
            else if (changedSets.Contains(id)) set.Advance();
        }

        foreach (var group in groups.Values)
        {
            if (current.TryGetValue(group.Id, out var saved))
                saved.RestoreState(group.Name, group.ParentId, group.Archived);
            else db.NomenclatureGroups.Add(NomenclatureGroup.Restore(group.Id, group.Name, group.ParentId, group.Archived));
        }
        db.NomenclatureGroupMemberships.AddRange(added.Select(pair => NomenclatureGroupMembership.Create(pair.PositionId, pair.GroupId)));
        await db.SaveChangesAsync(ct);
        var updated = groups.Keys.Count(current.ContainsKey);
        stats.Count("Локальные группы номенклатуры", groups.Count - updated, updated);
        stats.Count("Назначения групп номенклатуры", added.Length, 0);
    }

    private static void EnsureNomenclatureGroupsActive(IReadOnlyDictionary<Guid, BackupNomenclatureGroup> groups,
        IEnumerable<BackupNomenclatureMembership> memberships)
    {
        if (memberships.Any(pair => !groups.TryGetValue(pair.GroupId, out var group) || group.Archived))
            throw new ConflictException("Назначение из классификации указывает на отсутствующую или архивную группу.");
    }

    private static Dictionary<Guid, BackupNomenclatureGroup> ValidateNomenclatureTree(IEnumerable<BackupNomenclatureGroup> input)
    {
        var groups = new Dictionary<Guid, BackupNomenclatureGroup>();
        var names = new Dictionary<Guid, HashSet<string>>();
        foreach (var group in input)
        {
            if (group.Id == Guid.Empty || !groups.TryAdd(group.Id, group))
                throw new ConflictException("Копия содержит повторный или пустой идентификатор группы номенклатуры.");
            if (WorkTypeGroup.NormalizedNameOrNull(group.Name) is not { } name)
                throw new ConflictException(WorkTypeGroup.InvalidName);
            if (group.Archived) continue;
            var parentId = group.ParentId ?? Guid.Empty;
            if (!names.TryGetValue(parentId, out var siblings))
                names[parentId] = siblings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!siblings.Add(name))
                throw new ConflictException("Копия содержит одноимённые группы номенклатуры в одной ветке.");
        }
        var visited = new HashSet<Guid>();
        foreach (var group in groups.Values)
        {
            var trail = new HashSet<Guid>();
            for (var node = group; !visited.Contains(node.Id);)
            {
                if (!trail.Add(node.Id)) throw new ConflictException("В дереве групп номенклатуры из копии есть цикл.");
                if (node.ParentId is not { } parentId) break;
                if (!groups.TryGetValue(parentId, out var parent) || !node.Archived && parent.Archived)
                    throw new ConflictException("У группы номенклатуры из копии отсутствует подходящий родитель.");
                node = parent;
            }
            visited.UnionWith(trail);
        }
        return groups;
    }
}
