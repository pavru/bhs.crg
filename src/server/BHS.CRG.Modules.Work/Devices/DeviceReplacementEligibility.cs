using BHS.CRG.Modules.Ports;

namespace BHS.CRG.Modules.Work.Devices;

internal sealed class DeviceReplacementEligibility(IModuleClock clock, IModuleEmployees employees, IModuleActivityHistory history)
{
    internal async Task<bool> EmployeeActiveAsync(Guid employeeId, CancellationToken ct)
    {
        var employee = (await employees.GetAsync([employeeId], ct))?.SingleOrDefault();
        return employee is { Archived: false } && employee.NotWorkingOn(await clock.TodayAsync(ct)) is null;
    }

    internal async Task<bool> CanReplaceAsync(DeviceSession source, Guid instanceId, DateTimeOffset now, CancellationToken ct) =>
        await EligibleSourceAsync(source, instanceId, now, ct) && await EmployeeActiveAsync(source.EmployeeId, ct);

    internal async Task<bool> EligibleSourceAsync(DeviceSession source, Guid instanceId, DateTimeOffset now, CancellationToken ct)
    {
        if (source.InstanceId != instanceId || source.ReplacedById is not null || source.Grant != WorkModule.ReportOwn ||
            source.ClosedByDismissal == true || source.Revocation == DeviceRevocation.Dismissal)
            return false;

        if (source.Revocation != DeviceRevocation.Lost)
            return !source.IsRevokedAt(now) || source.SessionExpiresAt <= now;
        if (source.ClosedByDismissal == false) return true;
        if (source.RevokedAt is not { } revokedAt) return false;

        // У старого отзыва по утере признак мог отсутствовать. Событие хранит причину до перезаписи.
        var lost = await history.PreviousValueAsync(DeviceActions.Revoked, source.Id.ToString(),
            DeviceActions.ReasonLabel(DeviceRevocation.Lost), revokedAt, ct);
        return lost is not null && (lost.Value is null || lost.Value == DeviceActions.ReasonLabel(DeviceRevocation.Replacement));
    }
}
