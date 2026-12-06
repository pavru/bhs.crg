using BHS.CRG.Application.Backup;
using BHS.CRG.Application.Documents;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Common;
using BHS.CRG.Domain.Documents;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Infrastructure.Backup;

public partial class BackupService
{
    private async Task<BackupWorkTypeGroups> ExportWorkTypeGroupsAsync(CancellationToken ct)
    {
        var typeIds = await WorkTypeFamilyIdsAsync(ct);
        var validRecords = db.DomainObjects.Where(x => x.Facet == null && typeIds.Contains(x.CompositeTypeId)).Select(x => x.Id);
        return new(await db.WorkTypeGroups.OrderBy(x => x.Id)
                .Select(x => new BackupWorkTypeGroup(x.Id, x.Name, x.ParentId, x.Archived)).ToArrayAsync(ct),
            await db.WorkTypeGroupSets.Where(x => validRecords.Contains(x.WorkTypeId)).OrderBy(x => x.WorkTypeId)
                .Select(x => new BackupWorkTypeGroupSet(x.WorkTypeId)).ToArrayAsync(ct),
            await db.WorkTypeGroupMemberships.Where(x => validRecords.Contains(x.WorkTypeId))
                .OrderBy(x => x.WorkTypeId).ThenBy(x => x.GroupId)
                .Select(x => new BackupWorkTypeGroupMembership(x.WorkTypeId, x.GroupId)).ToArrayAsync(ct));
    }

    private async Task<Guid[]> WorkTypeFamilyIdsAsync(CancellationToken ct)
    {
        var types = await db.DocumentTypes.AsNoTracking().ToListAsync(ct);
        return CoreDirectories.Family(types, CoreRecordTypes.WorkTypeCode)?.Keys.ToArray() ?? [];
    }

    private Task LockWorkTypeGroupsAsync(CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({AdvisoryLockKeys.WorkTypeGroups})", ct);

    private async Task RestoreWorkTypeGroupsAsync(BackupWorkTypeGroups section, RestoreStats stats, List<string> warnings,
        CancellationToken ct)
    {
        var groups = ValidateGroupTree(section.Groups);
        var incomingSets = section.Sets.Select(x => x.WorkTypeId).ToHashSet();
        if (incomingSets.Count != section.Sets.Length || incomingSets.Contains(Guid.Empty)
            || section.Memberships.Distinct().Count() != section.Memberships.Length
            || section.Memberships.Any(x => !incomingSets.Contains(x.WorkTypeId)))
            throw new ConflictException("Копия содержит несогласованные назначения групп видов работ.");
        EnsureActiveGroups(groups, section.Memberships);

        if (incomingSets.Count > 0)
        {
            var typeIds = await WorkTypeFamilyIdsAsync(ct);
            var cards = await db.DomainObjects.Where(x => incomingSets.Contains(x.Id))
                .Select(x => new { x.Id, InFamily = x.Facet == null && typeIds.Contains(x.CompositeTypeId) }).ToListAsync(ct);
            if (cards.Count != incomingSets.Count)
                throw new ConflictException("Назначения из копии ссылаются на отсутствующие виды работ.");
            var retired = cards.Where(x => !x.InFamily).Select(x => x.Id).ToArray();
            if (retired.Length > 0)
            {
                incomingSets.ExceptWith(retired);
                warnings.Add($"Пропущены наборы назначений ({retired.Length}): карточки выведены из справочника видов работ.");
            }
        }

        var current = await db.WorkTypeGroups.ToDictionaryAsync(x => x.Id, ct);
        var merged = ValidateGroupTree(groups.Values.Concat(current.Values.Where(x => !groups.ContainsKey(x.Id))
            .Select(x => new BackupWorkTypeGroup(x.Id, x.Name, x.ParentId, x.Archived))));
        var existingPairs = await db.WorkTypeGroupMemberships
            .Select(x => new BackupWorkTypeGroupMembership(x.WorkTypeId, x.GroupId)).ToHashSetAsync(ct);
        EnsureActiveGroups(merged, existingPairs);

        var added = section.Memberships.Where(x => incomingSets.Contains(x.WorkTypeId) && !existingPairs.Contains(x)).ToArray();
        var changedSets = added.Select(x => x.WorkTypeId).ToHashSet();
        var currentSets = await db.WorkTypeGroupSets.Where(x => incomingSets.Contains(x.WorkTypeId))
            .ToDictionaryAsync(x => x.WorkTypeId, ct);
        foreach (var id in incomingSets)
        {
            if (!currentSets.TryGetValue(id, out var set))
                db.WorkTypeGroupSets.Add(WorkTypeGroupSet.Create(id));
            else if (changedSets.Contains(id)) set.Advance();
        }

        foreach (var group in groups.Values)
        {
            if (current.TryGetValue(group.Id, out var existing))
                existing.RestoreState(group.Name, group.ParentId, group.Archived);
            else
                db.WorkTypeGroups.Add(WorkTypeGroup.Restore(group.Id, group.Name, group.ParentId, group.Archived));
        }
        db.WorkTypeGroupMemberships.AddRange(added.Select(x => WorkTypeGroupMembership.Create(x.WorkTypeId, x.GroupId)));
        await db.SaveChangesAsync(ct);
        var updated = groups.Keys.Count(current.ContainsKey);
        stats.Count("Группы видов работ", groups.Count - updated, updated);
        stats.Count("Назначения групп видов работ", added.Length, 0);
    }

    private static void EnsureActiveGroups(IReadOnlyDictionary<Guid, BackupWorkTypeGroup> groups,
        IEnumerable<BackupWorkTypeGroupMembership> memberships)
    {
        if (memberships.Any(x => !groups.TryGetValue(x.GroupId, out var group) || group.Archived))
            throw new ConflictException("После восстановления действующее назначение указывало бы на отсутствующую или архивную группу.");
    }

    private static Dictionary<Guid, BackupWorkTypeGroup> ValidateGroupTree(IEnumerable<BackupWorkTypeGroup> input)
    {
        var groups = new Dictionary<Guid, BackupWorkTypeGroup>();
        var siblingNames = new Dictionary<Guid, HashSet<string>>();
        foreach (var group in input)
        {
            if (group.Id == Guid.Empty || !groups.TryAdd(group.Id, group))
                throw new ConflictException("Копия содержит повторный или пустой идентификатор группы видов работ.");
            var name = WorkTypeGroup.NormalizeName(group.Name);
            if (group.Archived) continue;
            var parent = group.ParentId ?? Guid.Empty;
            if (!siblingNames.TryGetValue(parent, out var names))
                siblingNames[parent] = names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!names.Add(name))
                throw new ConflictException("Копия содержит одноимённые группы видов работ в одной ветке.");
        }
        var validated = new HashSet<Guid>();
        foreach (var group in groups.Values)
        {
            var trail = new HashSet<Guid>();
            for (var current = group; !validated.Contains(current.Id);)
            {
                if (!trail.Add(current.Id))
                    throw new ConflictException("В дереве групп видов работ из копии есть цикл.");
                if (current.ParentId is not { } parentId) break;
                if (!groups.TryGetValue(parentId, out var parent) || !current.Archived && parent.Archived)
                    throw new ConflictException("В дереве групп видов работ из копии отсутствует подходящая родительская группа.");
                current = parent;
            }
            validated.UnionWith(trail);
        }
        return groups;
    }
}
