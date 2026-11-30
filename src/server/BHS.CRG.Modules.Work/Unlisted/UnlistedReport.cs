using BHS.CRG.Modules.Data;
using BHS.CRG.Modules.Work.Data;

namespace BHS.CRG.Modules.Work.Unlisted;

internal sealed class UnlistedReport : IIsolatedRecord
{
    private UnlistedReport() { }

    public Guid Id { get; private set; }
    public Guid EmployeeId { get; private set; }
    public Guid DeviceId { get; private set; }
    public Guid? ScopeInstanceId { get; private set; }
    public Guid? ReportScopeId { get; private set; }
    public DateOnly Date { get; private set; }
    public ReportShift Shift { get; private set; }
    public string CompanyTimeZoneId { get; private set; } = null!;
    public DateTimeOffset WindowEndsAt { get; private set; }
    public string SiteName { get; private set; } = null!;
    public decimal? Hours { get; private set; }
    public string? Note { get; private set; }
    public string Lines { get; private set; } = "[]";
    public long Seq { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }
    public DateTimeOffset? SubmittedAt { get; private set; }
    public Guid? BoundReportId { get; private set; }
    public string? Binding { get; private set; }

    internal static UnlistedReport Create(Guid id, Guid employeeId, Guid deviceId, Guid instanceId, Guid reportScopeId,
        DateOnly date, ReportShift shift,
        string companyZone, DateTimeOffset windowEndsAt, long seq, DateTimeOffset now) => new()
    {
        Id = id, EmployeeId = employeeId, DeviceId = deviceId, ScopeInstanceId = instanceId,
        ReportScopeId = reportScopeId, Date = date, Shift = shift,
        CompanyTimeZoneId = companyZone, WindowEndsAt = windowEndsAt, Seq = seq, CreatedAt = now, UpdatedAt = now,
    };

    internal void Edit(string siteName, decimal? hours, string? note, string lines, long seq, DateTimeOffset now)
    {
        SiteName = siteName;
        Hours = hours;
        Note = note;
        Lines = lines;
        Seq = seq;
        UpdatedAt = now;
    }

    internal void Submit(DateTimeOffset submittedAt, long seq, DateTimeOffset now)
    {
        SubmittedAt = submittedAt;
        Seq = seq;
        UpdatedAt = now;
    }

    internal void Bind(Guid reportId, string binding, long seq, DateTimeOffset now)
    {
        BoundReportId = reportId;
        Binding = binding;
        Seq = seq;
        UpdatedAt = now;
    }
}

internal sealed record UnlistedReportChange(long Seq, Guid ReportId, Guid ChangeId, string Operation,
    DateTimeOffset? DeviceTime, DateTimeOffset ServerTime) : IIsolatedRecord, IAppendOnly;
