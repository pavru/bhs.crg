using BHS.CRG.Domain.Schema;
using BHS.CRG.Modules.Plan.Data;
using BHS.CRG.Modules.Ports;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BHS.CRG.Modules.Plan.Matching;

/// <summary>Разовый перенос правил с подтверждённым происхождением после миграции схемы Plan.</summary>
public static class LegacyResourceMatches
{
    private const string LockName = "plan.resource_matches.name_and_unit";

    public static async Task RecoverAsync(
        PlanDbContext db, IModuleCatalog catalog, ILogger logger, CancellationToken ct)
    {
        var pending = db.ResourceMatches.Where(m => m.Kind != ResourceMatchKind.NameAndUnit && m.LegacyStatus == null);
        if (!await pending.AnyAsync(ct)) return;

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtext({LockName}))", ct);
        var legacy = await pending.ToDictionaryAsync(m => m.Id, ct);
        if (legacy.Count == 0) return;

        var evidence = await EvidenceAsync(db, legacy, ct);
        var known = await ResourceMatching.FindAsync(db, evidence.Values.SelectMany(g => g).Select(e => e.Key), ct);
        var targetIds = evidence.Values.SelectMany(g => g).Select(e => e.Rule.NomenclatureId).Distinct().ToArray();
        var live = targetIds.Length == 0
            ? []
            : (await catalog.RefsAsync(FunctionalTag.RoleNomenclature, targetIds, ct) ?? [])
                .Where(r => !r.Archived).Select(r => r.Id).ToHashSet();
        var targets = await HistoricalTargetsAsync(db, evidence.Keys, ct);

        foreach (var rule in legacy.Values) rule.RecordMigration(LegacyResourceMatchStatus.Unresolved);

        var migrated = 0;
        var conflicting = 0;
        foreach (var (pair, group) in evidence)
        {
            var sample = group.OrderByDescending(e => e.Rule.UpdatedAt).ThenBy(e => e.Rule.Id).First();
            var target = sample.Rule.NomenclatureId;
            var existing = known.GetValueOrDefault(sample.Key.Hash);
            if (targets[pair].Count != 1 || (existing is not null && existing.NomenclatureId != target))
            {
                foreach (var item in group) item.Rule.RecordMigration(LegacyResourceMatchStatus.Conflict);
                conflicting++;
                continue;
            }

            if (!live.Contains(target)) continue;
            if (existing is null)
                db.ResourceMatches.Add(ResourceMatch.Create(sample.Key, target, sample.Rule.UpdatedBy, sample.Rule.UpdatedByName));
            foreach (var item in group.Where(e => e.Rule.LegacyStatus != LegacyResourceMatchStatus.Conflict))
                item.Rule.RecordMigration(LegacyResourceMatchStatus.Migrated);
            migrated++;
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        logger.LogInformation(
            "Перенос правил материалов ЛСР: прежних правил {Legacy}, восстановлено пар {Migrated}, " +
            "пар с конфликтом {Conflicting}, правил без восстановления {Unresolved}",
            legacy.Count, migrated, conflicting, legacy.Values.Count(m => m.LegacyStatus == LegacyResourceMatchStatus.Unresolved));
    }

    private sealed record Evidence(ResourceMatchKey Key, ResourceMatch Rule);

    private static async Task<Dictionary<EstimateMaterialIdentity, List<Evidence>>> EvidenceAsync(
        PlanDbContext db, Dictionary<Guid, ResourceMatch> legacy, CancellationToken ct)
    {
        var ids = legacy.Keys.ToArray();
        var linked = db.EstimateRowMaterials.AsNoTracking()
            .Where(m => m.ResourceMatchId != null && ids.Contains(m.ResourceMatchId.Value))
            .Select(m => new { m.ResourceMatchId, m.NomenclatureId, m.SourceCode, m.SourceName, m.SourceUnit });
        var result = new Dictionary<EstimateMaterialIdentity, List<Evidence>>();
        await foreach (var material in linked.AsAsyncEnumerable().WithCancellation(ct))
        {
            var rule = legacy[material.ResourceMatchId!.Value];
            var source = rule.Kind == ResourceMatchKind.Code ? material.SourceCode : material.SourceName;
            if (rule.NomenclatureId != material.NomenclatureId
                || ResourceMatchKey.Legacy(rule.Kind, source)?.Hash != rule.KeyHash
                || ResourceMatchKey.Of(material.SourceName, material.SourceUnit) is not { } key)
                continue;

            var identity = EstimateMaterialIdentity.Of(material.SourceName, material.SourceUnit);
            if (!result.TryGetValue(identity, out var group)) result[identity] = group = [];
            group.Add(new(key, rule));
        }
        return result;
    }

    private static async Task<Dictionary<EstimateMaterialIdentity, HashSet<Guid>>> HistoricalTargetsAsync(
        PlanDbContext db, IEnumerable<EstimateMaterialIdentity> pairs, CancellationToken ct)
    {
        var result = pairs.ToDictionary(pair => pair, _ => new HashSet<Guid>());
        if (result.Count == 0) return result;
        var assigned = db.EstimateRowMaterials.AsNoTracking()
            .Where(m => m.NomenclatureId != null)
            .Select(m => new { m.SourceName, m.SourceUnit, m.NomenclatureId });
        await foreach (var material in assigned.AsAsyncEnumerable().WithCancellation(ct))
        {
            if (result.TryGetValue(EstimateMaterialIdentity.Of(material.SourceName, material.SourceUnit), out var targets))
                targets.Add(material.NomenclatureId!.Value);
        }
        return result;
    }
}
