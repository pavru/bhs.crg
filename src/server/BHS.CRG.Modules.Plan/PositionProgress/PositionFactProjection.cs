using System.Globalization;
using System.Numerics;
using BHS.CRG.Domain.Common;
using BHS.CRG.Modules.Exchange;
using BHS.CRG.Modules.Plan.Schedules;

namespace BHS.CRG.Modules.Plan.PositionProgress;

internal sealed record FactShare(ProgressTarget Target, decimal Volume);

internal sealed class PositionFactProjection
{
    private readonly PositionProgressSources sources;
    private readonly PositionFactAllocation? saved;
    private readonly bool hasFact;

    internal PositionFactProjection(PositionProgressSources sources, string key, EstimateActualWork fact,
        PositionFactAllocation? saved, bool hasFact)
    {
        this.sources = sources;
        this.saved = saved;
        this.hasFact = hasFact;
        Key = key;
        Fact = fact;
        Candidates = sources.Candidates(fact.Work.PlanItemId, fact.Work.SectionId).Where(t => t.Plan.IsPrimary).ToArray();
        Previous = saved?.Parts() ?? [];
        var (known, target) = Resolve();
        IsManual = !known;
        IsStale = !known && saved is not null && Previous.Length > 0
            && (!hasFact || saved.Fingerprint != Fingerprint(Previous));
        if (known)
            Shares = target is { Plan.IsPrimary: true } ? [new(target, fact.Work.Volume)] : [];
        else
            Shares = IsStale ? [] : Previous.Select(p => new FactShare(Target(p)!, p.Volume)).ToArray();
    }

    internal string Key { get; }
    internal EstimateActualWork Fact { get; }
    internal ProgressTarget[] Candidates { get; }
    internal FactPart[] Previous { get; }
    internal IReadOnlyList<FactShare> Shares { get; }
    internal bool IsManual { get; }
    internal bool IsStale { get; }
    internal decimal Remaining => IsManual ? Fact.Work.Volume - Shares.Sum(p => p.Volume) : 0m;
    internal Guid? UnitId => sources.Position(Fact.Work.PlanItemId)?.Key.UnitId;
    internal string? SectionName => sources.Section(Fact.Work.SectionId);

    // A changed target list invalidates the client's editing snapshot even if no saved share was affected.
    internal string Version
    {
        get
        {
            var targets = string.Join(';', Candidates.OrderBy(t => t.AssignmentId).Select(t =>
                FormattableString.Invariant($"{t.AssignmentId:N}:{t.Revision.Id:N}:{t.Revision.Current}:{t.Plan.Volume:G29}")));
            var stamp = Convert.FromHexString(ScheduleSource.Hash($"{saved?.Version:N}:{Fact.Fingerprint}:{IsManual}:{hasFact}:{targets}"));
            // Сторож If-Match принимает версии из десятичных цифр.
            return new BigInteger(stamp, isUnsigned: true, isBigEndian: true).ToString(CultureInfo.InvariantCulture);
        }
    }

    internal bool Mentions(Guid rowId) =>
        Candidates.Any(c => c.Plan.RowId == rowId) || Previous.Any(p => p.RowId == rowId);

    internal bool Editable(ProgressTarget target) => target.Revision.Current
        || Previous.Any(p => p.RevisionId == target.Revision.Id && p.AssignmentId == target.AssignmentId);

    internal FactPart[] Replace(IReadOnlyList<PositionFactPartWrite> requested)
    {
        if (!IsManual)
            throw new ConflictException("Факт уже связан с конкретной работой. Перечитайте выполнение.");
        var candidates = Candidates.Where(Editable).ToDictionary(t => t.AssignmentId);
        if (requested.Select(p => p.AssignmentId).Distinct().Count() != requested.Count)
            throw new InvalidRequestException("Укажите каждое назначение в разноске один раз.");
        var parts = new List<FactPart>();
        foreach (var part in requested)
        {
            if (part.Volume is <= 0m or >= 1_000_000_000_000m || decimal.Round(part.Volume, 4) != part.Volume)
                throw new InvalidRequestException("Укажите положительный объём с точностью до четырёх знаков после запятой.");
            if (!candidates.TryGetValue(part.AssignmentId, out var target))
                throw new InvalidRequestException("Назначение не входит в область этой разноски.");
            parts.Add(target.Part(part.Volume));
        }
        if (parts.Sum(p => p.Volume) > Fact.Work.Volume)
            throw new InvalidRequestException("Сумма частей превышает доступный принятый объём.");
        return [.. parts.OrderBy(p => p.AssignmentId)];
    }

    internal string Fingerprint(IEnumerable<FactPart> parts) => ScheduleSource.Hash(Fact.Fingerprint + ":" +
        string.Join(';', parts.OrderBy(p => p.AssignmentId).Select(p => Target(p) is { } target
            ? $"{p.RevisionId:N}:{p.RowId:N}:{p.AssignmentId:N}:{target.Plan.Item.WorkTypeId:N}:{target.Plan.Item.UnitId:N}:{target.Plan.Item.SectionId:N}"
            : $"missing:{p.AssignmentId:N}")));

    private ProgressTarget? Target(FactPart part) => Candidates.SingleOrDefault(t =>
        t.Revision.Id == part.RevisionId && t.Plan.RowId == part.RowId && t.AssignmentId == part.AssignmentId);

    private (bool Known, ProgressTarget? Target) Resolve()
    {
        var work = Fact.Work;
        if (!hasFact) return (false, null);
        if (Fact.ScheduleWorkId is { } workId) return sources.Trace(workId, work.PlanItemId, work.SectionId);
        if (Fact.NeedsReview || saved is not null) return (false, null);
        var automatic = sources.Automatic(work.PlanItemId, work.SectionId, work.Date,
            sources.Candidates(work.PlanItemId, work.SectionId));
        return (automatic is not null, automatic);
    }
}
