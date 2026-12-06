using BHS.CRG.Application.Backup;
using BHS.CRG.Application.Documents;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Common;
using BHS.CRG.Domain.Documents;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Infrastructure.Backup;

public partial class BackupService
{
    private async Task<BackupWorkTypeGroups> ExportWorkTypeGroupsAsync(CancellationToken ct) =>
        new(await db.WorkTypeGroups.OrderBy(x => x.Id)
                .Select(x => new BackupWorkTypeGroup(x.Id, x.Name, x.ParentId, x.Archived)).ToArrayAsync(ct),
            await db.WorkTypeGroupSets.OrderBy(x => x.WorkTypeId)
                .Select(x => new BackupWorkTypeGroupSet(x.WorkTypeId)).ToArrayAsync(ct),
            await db.WorkTypeGroupMemberships.OrderBy(x => x.WorkTypeId).ThenBy(x => x.GroupId)
                .Select(x => new BackupWorkTypeGroupMembership(x.WorkTypeId, x.GroupId)).ToArrayAsync(ct));

    private Task LockWorkTypeGroupsAsync(CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({AdvisoryLockKeys.WorkTypeGroups})", ct);

    private async Task RestoreWorkTypeGroupsAsync(BackupWorkTypeGroups section, RestoreStats stats, CancellationToken ct)
    {
        var groups = ValidateWorkTypeGroups(section);
        var workTypeIds = section.Sets.Select(x => x.WorkTypeId).ToHashSet();
        if (workTypeIds.Count > 0)
        {
            var family = CoreDirectories.Family(await db.DocumentTypes.AsNoTracking().ToListAsync(ct), CoreRecordTypes.WorkTypeCode);
            var typeIds = family?.Keys.ToArray() ?? [];
            var count = await db.DomainObjects.CountAsync(x => x.Facet == null && typeIds.Contains(x.CompositeTypeId)
                && workTypeIds.Contains(x.Id), ct);
            if (count != workTypeIds.Count)
                throw new ConflictException("Назначения из копии ссылаются на отсутствующие виды работ.");
        }

        await db.WorkTypeGroupSets.ExecuteDeleteAsync(ct);
        // Сначала снять ссылки дерева, чтобы RESTRICT позволил удалить всю прежнюю классификацию.
        await db.WorkTypeGroups.Where(x => x.ParentId != null)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.ParentId, (Guid?)null), ct);
        await db.WorkTypeGroups.ExecuteDeleteAsync(ct);
        db.WorkTypeGroups.AddRange(groups.Values.Select(x => WorkTypeGroup.Restore(x.Id, x.Name, x.ParentId, x.Archived)));
        db.WorkTypeGroupSets.AddRange(workTypeIds.Select(WorkTypeGroupSet.Create));
        db.WorkTypeGroupMemberships.AddRange(section.Memberships.Select(x => WorkTypeGroupMembership.Create(x.WorkTypeId, x.GroupId)));
        await db.SaveChangesAsync(ct);
        stats.Count("Группы видов работ", groups.Count, 0);
    }

    private static Dictionary<Guid, BackupWorkTypeGroup> ValidateWorkTypeGroups(BackupWorkTypeGroups section)
    {
        var groups = new Dictionary<Guid, BackupWorkTypeGroup>();
        var siblingNames = new Dictionary<Guid, HashSet<string>>();
        foreach (var group in section.Groups)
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
        var workTypeIds = section.Sets.Select(x => x.WorkTypeId).ToHashSet();
        if (workTypeIds.Count != section.Sets.Length || workTypeIds.Contains(Guid.Empty)
            || section.Memberships.Distinct().Count() != section.Memberships.Length
            || section.Memberships.Any(x => !workTypeIds.Contains(x.WorkTypeId)
                || !groups.TryGetValue(x.GroupId, out var group) || group.Archived))
            throw new ConflictException("Копия содержит несогласованные назначения групп видов работ.");
        return groups;
    }
}
