using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using BHS.CRG.Modules.Plan.Data;
using BHS.CRG.Modules.Plan.Distribution;
using BHS.CRG.Modules.Ports;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Modules.Plan.Schedules;

internal sealed record SchedulePart(Guid RowId, Guid? SourceAssignmentId, PlanItemKey Item, string Name, decimal? Volume,
    bool IsPrimary, int Order, string? Number)
{
    public (Guid Assignment, Guid? Section) Key => (SourceAssignmentId ?? RowId, Item.SectionId);
}

internal sealed record ScheduleSource(IReadOnlyList<SchedulePart> Parts, int Unmapped, string Fingerprint)
{
    private sealed record Row(Guid Id, Guid RevisionId, int Order, string? Number, string Name, string? LsrSection, decimal? SourceVolume, decimal? Volume,
        decimal? Factor, Guid? PlanItemId, Guid? WorkTypeId, Guid? UnitId);

    private sealed record Assignment(Guid? Id, Guid WorkType, Guid Unit, string Name, decimal? Volume,
        decimal? Factor, bool IsPrimary, bool Explicit = false);

    // Строки выбранной редакции, включая прежнюю, без денежных полей.
    public static async Task<ScheduleSource> ReadAsync(PlanDbContext db, IModuleWorkTypes workTypes,
        Guid revision, Guid construction, Guid? estimateSection, CancellationToken ct) =>
        (await ReadManyAsync(db, workTypes, construction, new Dictionary<Guid, Guid?> { [revision] = estimateSection }, ct))[revision];

    internal static async Task<IReadOnlyDictionary<Guid, ScheduleSource>> ReadManyAsync(PlanDbContext db,
        IModuleWorkTypes? workTypes, Guid construction, IReadOnlyDictionary<Guid, Guid?> revisions, CancellationToken ct)
    {
        var revisionIds = revisions.Keys.ToArray();
        var rows = await db.EstimateRows.AsNoTracking()
            .Where(r => revisionIds.Contains(r.RevisionId) && r.Kind == EstimateRowKind.Work)
            .OrderBy(r => r.Order).ThenBy(r => r.Id)
            .Select(r => new Row(r.Id, r.RevisionId, r.Order, r.Number ?? r.NumberInSection, r.Name, r.LsrSectionCode, r.SourceVolume, r.Volume, r.Factor,
                r.PlanItemId, r.WorkTypeId, r.UnitId))
            .ToListAsync(ct);
        var stored = await (from a in db.EstimateWorkAssignments.AsNoTracking()
                            join row in db.EstimateRows.AsNoTracking() on a.RowId equals row.Id
                            where revisionIds.Contains(row.RevisionId) && row.PlanItemId != null && a.PlanItemId != null
                            select a).OrderBy(a => a.Id).ToListAsync(ct);
        var addedTypes = stored.Where(x => !x.IsPrimary).Select(x => x.WorkTypeId).Distinct().ToArray();
        var names = workTypes is null || addedTypes.Length == 0 ? new Dictionary<Guid, string>()
            : (await workTypes.GetAsync(addedTypes, ct) ?? []).ToDictionary(x => x.Id, x => x.DisplayName);
        var byRow = stored.ToLookup(x => x.RowId);
        var rowsByRevision = rows.ToLookup(x => x.RevisionId);
        var withDistribution = revisions.Where(x => x.Value is null).Select(x => x.Key).ToArray();
        var rules = (await db.DistributionRules.AsNoTracking().Where(x => withDistribution.Contains(x.RevisionId))
            .ToListAsync(ct)).ToLookup(x => x.RevisionId);
        var portions = (await db.DistributionParts.AsNoTracking().Where(x => withDistribution.Contains(x.RevisionId))
            .ToListAsync(ct)).ToLookup(x => x.RevisionId);
        return revisions.ToDictionary(x => x.Key, x =>
            Build(rowsByRevision[x.Key].ToArray(), byRow, names, rules[x.Key].ToArray(), portions[x.Key].ToArray(),
                construction, x.Value));
    }

    private static ScheduleSource Build(Row[] rows, ILookup<Guid, EstimateWorkAssignment> byRow,
        Dictionary<Guid, string> names, DistributionRule[] rules, DistributionPart[] portions,
        Guid construction, Guid? estimateSection)
    {
        var mapped = rows.Where(r => r.PlanItemId.HasValue && r.WorkTypeId.HasValue && r.UnitId.HasValue).ToArray();
        var unmapped = rows.Length - mapped.Length;
        Assignment[] Of(Row row) => byRow.Contains(row.Id)
            ? [.. byRow[row.Id].Select(a => new Assignment(a.Id, a.WorkTypeId, a.UnitId,
                a.IsPrimary ? row.Name : names.GetValueOrDefault(a.WorkTypeId, row.Name),
                a.Volume, a.Factor, a.IsPrimary, a.Mode == AssignmentVolumeMode.Explicit))]
            : [new(null, row.WorkTypeId!.Value, row.UnitId!.Value, row.Name, row.Volume, row.Factor, true)];
        IReadOnlyList<SchedulePart> parts;
        if (estimateSection is { } section)
            parts = [.. mapped.SelectMany(row => Of(row).Select(a => Part(row, a, construction, section, a.Volume)))];
        else
        {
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
            assignment.Name, volume, assignment.IsPrimary, row.Order, row.Number);

    private static string? Quantity(decimal? volume) => volume?.ToString("G29", CultureInfo.InvariantCulture);
    internal static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
