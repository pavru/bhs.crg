using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using BHS.CRG.Modules.Plan.Data;
using BHS.CRG.Modules.Plan.Distribution;
using BHS.CRG.Modules.Ports;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Modules.Plan.Schedules;

internal sealed record SchedulePart(Guid RowId, Guid? SourceAssignmentId, PlanItemKey Item, string Name, decimal? Volume)
{
    public (Guid Assignment, Guid? Section) Key => (SourceAssignmentId ?? RowId, Item.SectionId);
}

internal sealed record ScheduleSource(IReadOnlyList<SchedulePart> Parts, int Unmapped, string Fingerprint)
{
    private sealed record Row(Guid Id, string Name, string? LsrSection, decimal? SourceVolume, decimal? Volume,
        decimal? Factor, Guid? PlanItemId, Guid? WorkTypeId, Guid? UnitId);

    private sealed record Assignment(Guid? Id, Guid WorkType, Guid Unit, string Name, decimal? Volume,
        decimal? Factor, bool Explicit = false);

    // Строки выбранной редакции, включая прежнюю, без денежных полей.
    public static async Task<ScheduleSource> ReadAsync(
        PlanDbContext db, IModuleWorkTypes workTypes, Guid revision, Guid construction, Guid? estimateSection, CancellationToken ct)
    {
        var rows = await db.EstimateRows.AsNoTracking().Where(r => r.RevisionId == revision && r.Kind == EstimateRowKind.Work)
            .OrderBy(r => r.Order).ThenBy(r => r.Id)
            .Select(r => new Row(r.Id, r.Name, r.LsrSectionCode, r.SourceVolume, r.Volume, r.Factor,
                r.PlanItemId, r.WorkTypeId, r.UnitId))
            .ToListAsync(ct);
        var mapped = rows.Where(r => r.PlanItemId.HasValue && r.WorkTypeId.HasValue && r.UnitId.HasValue).ToArray();
        var unmapped = rows.Count - mapped.Length;
        var stored = await (from a in db.EstimateWorkAssignments.AsNoTracking()
                            join row in db.EstimateRows.AsNoTracking() on a.RowId equals row.Id
                            where row.RevisionId == revision && row.PlanItemId != null && a.PlanItemId != null
                            select a).OrderBy(a => a.Id).ToListAsync(ct);
        var addedTypes = stored.Where(x => !x.IsPrimary).Select(x => x.WorkTypeId).Distinct().ToArray();
        var names = addedTypes.Length == 0 ? new Dictionary<Guid, string>()
            : (await workTypes.GetAsync(addedTypes, ct) ?? []).ToDictionary(x => x.Id, x => x.DisplayName);
        var byRow = stored.ToLookup(x => x.RowId);
        Assignment[] Of(Row row) => byRow.Contains(row.Id)
            ? [.. byRow[row.Id].Select(a => new Assignment(a.Id, a.WorkTypeId, a.UnitId,
                a.IsPrimary ? row.Name : names.GetValueOrDefault(a.WorkTypeId, row.Name),
                a.Volume, a.Factor, a.Mode == AssignmentVolumeMode.Explicit))]
            : [new(null, row.WorkTypeId!.Value, row.UnitId!.Value, row.Name, row.Volume, row.Factor)];
        IReadOnlyList<SchedulePart> parts;
        if (estimateSection is { } section)
            parts = [.. mapped.SelectMany(row => Of(row).Select(a => Part(row, a, construction, section, a.Volume)))];
        else
        {
            var rules = await db.DistributionRules.AsNoTracking().Where(r => r.RevisionId == revision).ToListAsync(ct);
            var portions = await db.DistributionParts.AsNoTracking().Where(r => r.RevisionId == revision).ToListAsync(ct);
            var distribution = DistributionLines.Evaluate(
                [.. mapped.Select(r => new LineInput(r.Id, r.LsrSection, r.SourceVolume))], rules, portions);
            parts = [.. mapped.Zip(distribution.Lines)
                .SelectMany(pair => Of(pair.First).SelectMany(a => Split(pair.First, a, pair.Second, construction)))];
        }

        return new(parts, unmapped, Hash(string.Join('\n', parts.OrderBy(p => p.RowId).ThenBy(p => p.Key.Assignment).ThenBy(p => p.Item.SectionId)
            .Select(p => FormattableString.Invariant(
                $"{p.Key.Assignment:N}:{p.Item.WorkTypeId:N}:{p.Item.UnitId:N}:{p.Item.SectionId:N}:{Quantity(p.Volume)}"))
            .Prepend(unmapped.ToString(CultureInfo.InvariantCulture)))));
    }

    private static IEnumerable<SchedulePart> Split(Row row, Assignment assignment, LineState distribution, Guid construction)
    {
        if (distribution.Source != LineSource.Parts)
        {
            Guid? section = distribution.Targets.Count > 0 ? distribution.Targets[0] : null;
            yield return Part(row, assignment, construction, section, assignment.Volume);
            yield break;
        }

        var shares = distribution.Parts.OrderBy(p => p.SectionId)
            .Select(p => (Section: (Guid?)p.SectionId, p.Quantity)).ToList();
        if (distribution.Rest is > 0m)
            shares.Add((null, distribution.Rest.Value));
        var explicitVolumes = assignment.Explicit && assignment.Volume is { } volume
            ? AssignmentDistribution.Explicit(volume, row.SourceVolume, shares.Select(x => x.Quantity).ToArray())
            : null;
        for (var i = 0; i < shares.Count; i++)
        {
            var part = shares[i];
            yield return Part(row, assignment, construction, part.Section,
                explicitVolumes?[i] ?? DistributionMath.ToPlan(part.Quantity, assignment.Factor));
        }
    }

    private static SchedulePart Part(Row row, Assignment assignment, Guid construction, Guid? section, decimal? volume) =>
        new(row.Id, assignment.Id, new PlanItemKey(assignment.WorkType, construction, section, assignment.Unit),
            assignment.Name, volume);

    private static string? Quantity(decimal? volume) => volume?.ToString("G29", CultureInfo.InvariantCulture);
    internal static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
