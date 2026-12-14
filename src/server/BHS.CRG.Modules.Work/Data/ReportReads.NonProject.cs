using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Modules.Work.Data;

public sealed partial class ReportReads
{
    internal async Task<Dictionary<Guid, (int Count, decimal? Volume)>> NonProjectAssignmentFactsAsync(
        Guid[] permittedAssignments, CancellationToken ct)
    {
        if (permittedAssignments.Length == 0) return [];
        var facts = await db.Set<Report>().AsNoTracking()
            .Where(r => r.IsNonProject && r.Status == ReportStatus.Accepted)
            .SelectMany(r => r.Lines)
            .Where(l => l.DailyAssignmentId.HasValue && permittedAssignments.Contains(l.DailyAssignmentId.Value))
            .GroupBy(l => l.DailyAssignmentId!.Value)
            .Select(g => new
            {
                Id = g.Key,
                Count = g.Count(),
                Volume = g.Count(l => l.Volume != null) > 0 ? g.Sum(l => l.Volume) : null,
            }).ToListAsync(ct);
        return facts.ToDictionary(f => f.Id, f => (f.Count, f.Volume));
    }

    internal Task<Dictionary<Guid, decimal>> NonProjectAcceptedHoursAsync(
        ReportViewer viewer, DateOnly from, DateOnly to, CancellationToken ct) =>
        Visible(viewer).AsNoTracking()
            .Where(r => r.Date >= from && r.Date <= to && r.Status == ReportStatus.Accepted && r.Hours != null)
            .GroupBy(r => r.EmployeeId).Select(g => new { EmployeeId = g.Key, Hours = g.Sum(r => r.Hours!.Value) })
            .ToDictionaryAsync(r => r.EmployeeId, r => r.Hours, ct);

    private IQueryable<Report> NonProjectQueue(ReportViewer viewer, Guid? userId, DateOnly? closedThrough)
    {
        var query = Visible(viewer).Where(ContentReadable(viewer.EmployeeId, userId))
            .Where(r => r.Status == ReportStatus.Submitted);
        return closedThrough is { } date ? query.Where(r => r.Date > date) : query;
    }

    private IQueryable<Report> ChangedAccepted(IQueryable<Report> reports) =>
        reports.Where(ReviewMarks.Of(ReviewMarks.AcceptedChanged)!.Has!(Sources(null)));

    internal Task<int> NonProjectChangedCountAsync(ReportViewer viewer, Guid? userId, DateOnly? closedThrough, CancellationToken ct) =>
        ChangedAccepted(NonProjectQueue(viewer, userId, closedThrough)).CountAsync(ct);

    internal Task<HashSet<Guid>> NonProjectMarkedIdsAsync(ReportViewer viewer, Guid[] ids, ReviewMark mark, CancellationToken ct) =>
        Visible(viewer).Where(r => ids.Contains(r.Id)).Where(mark.Has!(Sources(null))).Select(r => r.Id).ToHashSetAsync(ct);

    internal Task<List<Report>> NonProjectHistoryAsync(ReportViewer viewer, Guid? userId, DateOnly? through,
        bool corrected, int offset, int limit, CancellationToken ct)
    {
        var query = Visible(viewer).Where(ContentReadable(viewer.EmployeeId, userId));
        query = corrected ? query.Where(r => r.CurrentVersion > 1)
            : through is { } date ? query.Where(r => r.Date <= date && r.Status != ReportStatus.Draft)
            : query.Where(_ => false);
        return Full(query.OrderByDescending(r => r.Date).ThenBy(r => r.EmployeeId).ThenBy(r => r.Shift).ThenBy(r => r.Id)
            .Skip(offset).Take(limit)).ToListAsync(ct);
    }

    internal Task<List<Report>> NonProjectQueueAsync(ReportViewer viewer, Guid? userId, DateOnly? closedThrough,
        int offset, int limit, CancellationToken ct)
    {
        var query = NonProjectQueue(viewer, userId, closedThrough);
        return Full(query.OrderBy(r => r.Date).ThenBy(r => r.EmployeeId).ThenBy(r => r.Shift).ThenBy(r => r.Id)
            .Skip(offset).Take(limit)).ToListAsync(ct);
    }
}
