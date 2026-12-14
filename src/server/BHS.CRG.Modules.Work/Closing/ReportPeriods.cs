using BHS.CRG.Domain.Common;
using BHS.CRG.Modules.Data;
using BHS.CRG.Modules.Ports;
using BHS.CRG.Modules.Work.Data;

namespace BHS.CRG.Modules.Work.Closing;

internal sealed class ReportPeriodClosedException(string message, DateOnly? closedThrough = null) : ConflictException(message)
{
    public DateOnly? ClosedThrough { get; } = closedThrough;
}

public sealed class ReportPeriods(WorkDbContext db, IModulePeriods periods)
{
    public async Task<PeriodBoundaries> UnderWriteLockAsync(CancellationToken ct)
    {
        await OpenPeriodWrite.HoldAsync(db, ct);
        return await periods.BoundariesAsync(ct);
    }

    public Task<PeriodBoundaries> CurrentAsync(CancellationToken ct) => periods.BoundariesAsync(ct);

    public Task<(Guid Id, DateTimeOffset At)?> ClosingAsync(Report report, CancellationToken ct) =>
        report.IsNonProject ? periods.CompanyClosingAsync(report.Date, ct)
            : periods.ClosingAsync(report.ConstructionId!.Value, report.Date, ct);

    public static bool IsClosed(PeriodBoundaries boundaries, Guid site, DateOnly date) =>
        boundaries.IsClosed(date, new PeriodContour.Construction(site));

    public static bool IsClosed(PeriodBoundaries boundaries, Report report) =>
        boundaries.IsClosed(report.Date, ContourOf(report));

    private static PeriodContour ContourOf(Report report) => report.IsNonProject
        ? new PeriodContour.Company() : new PeriodContour.Construction(report.ConstructionId!.Value);

    public static bool DeliveryAllowed(LinePhoto photo, bool closed, (Guid Id, DateTimeOffset At)? closing) =>
        !closed || (closing is { } period && photo.DeclaredBeforeClosing(period.Id, period.At));

    public static void EnsureOpen(PeriodBoundaries boundaries, Report report)
    {
        if (report.IsNonProject && boundaries.ClosedThrough(new PeriodContour.Company()) is { } through && report.Date <= through)
            throw new ReportPeriodClosedException(
                $"Период компании закрыт: исправление — новой версией (POST /api/work/nonproject/reports/{report.Id}/correction).",
                through);
        EnsureOpen(boundaries, ContourOf(report), report.Date, report.Id);
    }

    public static void EnsureOpen(PeriodBoundaries boundaries, Guid site, DateOnly date, Guid? reportId = null)
        => EnsureOpen(boundaries, new PeriodContour.Construction(site), date, reportId);

    internal static void EnsureOpen(PeriodBoundaries boundaries, PeriodContour contour, DateOnly date, Guid? reportId = null)
    {
        if (boundaries.ClosedThrough(contour) is not { } through || date > through) return;

        throw reportId is { } id ? ClosedReport(id, through)
            : new ReportPeriodClosedException("Период закрыт: новый отчёт на эту дату завести нельзя.", through);
    }

    internal static ConflictException ClosedReport(Guid id, DateOnly? closedThrough = null) =>
        new ReportPeriodClosedException($"Период закрыт: исправление — новой версией (POST /api/work/reports/{id}/correction).", closedThrough);
}
