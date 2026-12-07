using BHS.CRG.Modules.Work;
using BHS.CRG.Modules.Work.DailyAssignments;
using BHS.CRG.Modules.Work.Devices;
using Microsoft.AspNetCore.DataProtection;

namespace BHS.CRG.Tests.Work;

public sealed class DailyAssignmentProofTests
{
    [Fact]
    public void PreviouslyIssuedProofCanBeReadAfterRestartWithTheSameKeyRing()
    {
        var folder = Directory.CreateTempSubdirectory("bhs-crg-assignment-proof-");
        try
        {
            var device = new FieldDeviceAccess(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
                WorkModule.ReportOwn, DateTimeOffset.UtcNow.AddHours(1), null, null);
            var site = Guid.NewGuid();
            var date = new DateOnly(2026, 12, 7);
            var row = new DailyAssignmentRow(null, Guid.NewGuid(), Guid.NewGuid(), null, Guid.NewGuid(),
                "Прокладка кабеля", null, false, null);
            var issued = new DailyAssignmentProofs(DataProtectionProvider.Create(folder)).Issue(device, site, date, row);
            var restarted = new DailyAssignmentProofs(DataProtectionProvider.Create(folder));
            var stamp = restarted.Read(issued);
            Assert.Equal(new DailyAssignmentProof(device.InstanceId, device.EmployeeId, site, date, null,
                row.ScheduleWorkId, row.WorkTypeId, row.SectionId, row.UnitId, row.Name), stamp);
            var refusal = Assert.Throws<FieldReportRefusal>(() => restarted.Read("!" + issued));
            Assert.Equal("assignment-link-invalid", refusal.Reason);
        }
        finally { folder.Delete(recursive: true); }
    }
}
