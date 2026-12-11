using BHS.CRG.Modules.Work.Data;

namespace BHS.CRG.Modules.Work.Devices;

internal sealed class FieldReportRefusal(int status, string reason) : Exception(reason)
{
    public int Status { get; } = status;
    public string Reason { get; } = reason;
}

internal sealed class FieldReportDelivery(DeviceSessions sessions, FieldDeviceAccess initialAccess, string token,
    bool assignmentWrite = false)
{
    internal FieldDeviceAccess Access { get; private set; } = initialAccess;
    internal bool AssignmentWrite => assignmentWrite;
    private DateTimeOffset _checkedAt;

    // В той же транзакции, что отчёт. Если отзыв уже получил замок, используем обновлённые ограничения сессии.
    internal async Task LockAsync(CancellationToken ct)
    {
        await sessions.LockSessionAsync(Access.DeviceId, ct);
        (Access, _checkedAt) = await sessions.CheckDeliveryAsync(token, Access.DeviceId, ct);
    }

    internal async Task CheckReadAsync(CancellationToken ct)
    {
        (Access, _checkedAt) = await sessions.CheckDeliveryAsync(token, Access.DeviceId, ct);
        if (Access.RevokedOn is not null) throw new FieldReportRefusal(403, "device-revoked");
    }

    internal void EnsureDate(Guid employeeId, DateOnly date)
    {
        if (!Access.AllowsReport(employeeId, date, delivering: true, _checkedAt))
            throw new FieldReportRefusal(403, "device-revoked");
    }

    internal void EnsureStillActive()
    {
        if (Access.RevokedOn is not null)
            throw new FieldReportRefusal(403, "device-revoked");
    }

    internal void EnsureOwnReportEdit(Report report, bool confirmed)
    {
        if (report.EnteredByUserId is not null && !confirmed)
            throw new FieldReportRefusal(409, "manager-report-conflict");
    }
}
