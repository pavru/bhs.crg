using System.Security.Cryptography;
using System.Text.Json;
using BHS.CRG.Modules.Work.DailyAssignments;
using BHS.CRG.Modules.Work.Devices;
using Microsoft.AspNetCore.DataProtection;

namespace BHS.CRG.Modules.Work.NonProject;

internal sealed class NonProjectAssignmentProofs(IDataProtectionProvider provider)
{
    private readonly IDataProtector _protector = provider.CreateProtector("bhs.work.field.non-project-assignment.v1");

    private sealed record Proof(
        Guid InstanceId, Guid EmployeeId, Guid AssignmentId, DateOnly Date, Guid? WorkTypeId, Guid? UnitId, string? Description);

    internal string Issue(FieldDeviceAccess device, DailyAssignmentDecision row) =>
        _protector.Protect(JsonSerializer.Serialize(For(device, row)));

    internal void Verify(string? token, FieldDeviceAccess device, DailyAssignmentDecision row)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 8192) throw Invalid();
        try
        {
            if (JsonSerializer.Deserialize<Proof>(_protector.Unprotect(token)) != For(device, row))
                throw Invalid();
        }
        catch (CryptographicException) { throw Invalid(); }
        catch (JsonException) { throw Invalid(); }
    }

    private static Proof For(FieldDeviceAccess device, DailyAssignmentDecision row) =>
        new(device.InstanceId, row.EmployeeId, row.Id, row.Date, row.WorkTypeId, row.UnitId,
            row.WorkTypeId is null ? row.Name : null);

    internal static FieldReportRefusal Invalid() => new(400, "assignment-link-invalid");
}
