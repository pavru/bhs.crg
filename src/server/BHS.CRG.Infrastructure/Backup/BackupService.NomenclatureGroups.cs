using BHS.CRG.Application.Backup;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Common;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Infrastructure.Backup;

public partial class BackupService
{
    private async Task<BackupNomenclatureGroups> ExportNomenclatureGroupsAsync(CancellationToken ct) =>
        new([],
            await db.NomenclatureGroupSets.OrderBy(x => x.PositionId)
                .Select(x => new BackupNomenclatureGroupSet(x.PositionId)).ToArrayAsync(ct),
            await db.NomenclatureGroupMemberships.OrderBy(x => x.PositionId).ThenBy(x => x.GroupId)
                .Select(x => new BackupNomenclatureMembership(x.PositionId, x.GroupId)).ToArrayAsync(ct),
            Format: TypedGroupsFormat);

    private async Task RestoreNomenclatureGroupsAsync(BackupNomenclatureGroups section, RestoreStats stats,
        List<string> warnings, CancellationToken ct)
    {
        if (!IsTypedClassificationSection(section.Format, "Группы номенклатуры", warnings)) return;
        if (section.Groups.Length > 0) throw new ConflictException("Типизированные группы должны лежать в общих данных.");
        var positionIds = section.Sets.Select(set => set.PositionId).ToHashSet();
        if (positionIds.Count != section.Sets.Length || positionIds.Contains(Guid.Empty)
            || section.Memberships.Distinct().Count() != section.Memberships.Length
            || section.Memberships.Any(pair => !positionIds.Contains(pair.PositionId)))
            throw new ConflictException("Копия содержит несогласованные наборы назначений номенклатуры.");
        await EnsureActiveGroupsAsync(ClassificationTrees.Nomenclature, section.Memberships.Select(pair => pair.GroupId), ct);

        var validPositions = await db.DomainObjects.CountAsync(card =>
            positionIds.Contains(card.Id) && card.ScopeLevel == CatalogScope.System && card.ScopeId == null
            && card.Facet == null && card.CompositeTypeId != ClassificationTrees.GroupTypeId, ct);
        if (validPositions != positionIds.Count)
            throw new ConflictException("Копия содержит назначения на отсутствующие или несистемные карточки.");

        var existingPairs = await db.NomenclatureGroupMemberships
            .Select(x => new BackupNomenclatureMembership(x.PositionId, x.GroupId)).ToHashSetAsync(ct);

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

        db.NomenclatureGroupMemberships.AddRange(added.Select(pair => NomenclatureGroupMembership.Create(pair.PositionId, pair.GroupId)));
        await db.SaveChangesAsync(ct);
        stats.Count("Назначения групп номенклатуры", added.Length, 0);
    }
}
