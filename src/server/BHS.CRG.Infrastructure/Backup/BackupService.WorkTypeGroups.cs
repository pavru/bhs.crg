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
        return new([],
            await db.WorkTypeGroupSets.Where(x => validRecords.Contains(x.WorkTypeId)).OrderBy(x => x.WorkTypeId)
                .Select(x => new BackupWorkTypeGroupSet(x.WorkTypeId)).ToArrayAsync(ct),
            await db.WorkTypeGroupMemberships.Where(x => validRecords.Contains(x.WorkTypeId))
                .OrderBy(x => x.WorkTypeId).ThenBy(x => x.GroupId)
                .Select(x => new BackupWorkTypeGroupMembership(x.WorkTypeId, x.GroupId)).ToArrayAsync(ct),
            Format: TypedGroupsFormat);
    }

    private async Task<Guid[]> WorkTypeFamilyIdsAsync(CancellationToken ct)
    {
        var types = await db.DocumentTypes.AsNoTracking().ToListAsync(ct);
        var roots = CoreDirectories.CompatibleRoots(types, CoreRecordTypes.WorkTypeCode).Select(type => type.Id).ToArray();
        // Вложенный сотрудник может хранить прежний набор, доступный для явного снятия.
        return CoreDirectories.Descendants(types, roots, directoriesOnly: false).Keys.ToArray();
    }

    private Task LockWorkTypeGroupsAsync(CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({AdvisoryLockKeys.WorkTypeGroups})", ct);

    private async Task RestoreWorkTypeGroupsAsync(BackupWorkTypeGroups section, RestoreStats stats, List<string> warnings,
        CancellationToken ct)
    {
        if (!IsTypedClassificationSection(section.Format, "Группы видов работ", warnings)) return;
        if (section.Groups.Length > 0) throw new ConflictException("Типизированные группы должны лежать в общих данных.");
        var incomingSets = section.Sets.Select(x => x.WorkTypeId).ToHashSet();
        if (incomingSets.Count != section.Sets.Length || incomingSets.Contains(Guid.Empty)
            || section.Memberships.Distinct().Count() != section.Memberships.Length
            || section.Memberships.Any(x => !incomingSets.Contains(x.WorkTypeId)))
            throw new ConflictException("Копия содержит несогласованные назначения групп видов работ.");
        await EnsureActiveGroupsAsync(ClassificationTrees.WorkType, section.Memberships.Select(pair => pair.GroupId), ct);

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

        var existingPairs = await db.WorkTypeGroupMemberships
            .Select(x => new BackupWorkTypeGroupMembership(x.WorkTypeId, x.GroupId)).ToHashSetAsync(ct);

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

        db.WorkTypeGroupMemberships.AddRange(added.Select(x => WorkTypeGroupMembership.Create(x.WorkTypeId, x.GroupId)));
        await db.SaveChangesAsync(ct);
        stats.Count("Назначения групп видов работ", added.Length, 0);
    }
}
