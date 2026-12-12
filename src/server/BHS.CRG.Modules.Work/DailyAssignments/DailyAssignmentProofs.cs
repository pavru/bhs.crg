using System.Security.Cryptography;
using System.Text.Json;
using BHS.CRG.Modules.Work.Devices;
using Microsoft.AspNetCore.DataProtection;

namespace BHS.CRG.Modules.Work.DailyAssignments;

internal sealed record DailyAssignmentProof(
    Guid InstanceId, Guid EmployeeId, Guid ConstructionId, DateOnly Date, Guid? DailyAssignmentId,
    Guid? ScheduleWorkId, Guid WorkTypeId, Guid? SectionId, Guid UnitId, string Name, DateTimeOffset? ExtraIssuedAt = null);

public sealed class DailyAssignmentProofs(IDataProtectionProvider provider)
{
    private readonly IDataProtector _protector = provider.CreateProtector("bhs.work.field.daily-assignment.v1");

    internal string Issue(FieldDeviceAccess device, Guid site, DateOnly date, DailyAssignmentRow row,
        DateTimeOffset? extraIssuedAt = null) =>
        _protector.Protect(JsonSerializer.Serialize(new DailyAssignmentProof(device.InstanceId, device.EmployeeId,
            site, date, row.ScheduleWorkId is null ? row.Id : null, row.ScheduleWorkId, row.WorkTypeId,
            row.SectionId, row.UnitId, row.Name, extraIssuedAt)));

    internal DailyAssignmentProof Read(string value)
    {
        if (value.Length > 8192) throw Invalid();
        try
        {
            return JsonSerializer.Deserialize<DailyAssignmentProof>(_protector.Unprotect(value)) ?? throw Invalid();
        }
        catch (CryptographicException) { throw Invalid(); }
        catch (JsonException) { throw Invalid(); }
    }

    internal static FieldReportRefusal Invalid() => new(400, "assignment-link-invalid");
}
