using BHS.CRG.Modules.Access;
using BHS.CRG.Modules.Ports;
using BHS.CRG.Modules.Work.Data;
using BHS.CRG.Modules.Work.Devices;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Modules.Work.Unlisted;

internal sealed class UnlistedAccess(WorkDbContext db, IModuleEmployees employees, IModuleConstructions constructions)
{
    internal IQueryable<UnlistedReport> Own(FieldDeviceAccess access) => Own(db, access);

    internal static IQueryable<UnlistedReport> Own(WorkDbContext db, FieldDeviceAccess access) => db.Set<UnlistedReport>()
        .Where(r => r.EmployeeId == access.EmployeeId &&
            (r.ScopeInstanceId == access.InstanceId && r.ReportScopeId == access.ReportScopeId
            // В старой копии область может отсутствовать. Проверяем устройство-источник в этом экземпляре.
            || r.ReportScopeId == null && r.ScopeInstanceId == null && r.DeviceId == access.ReportScopeId
                && db.DeviceSessions.Any(s => s.Id == r.DeviceId && s.EmployeeId == access.EmployeeId
                    && s.InstanceId == access.InstanceId)));

    // При заведении глобальный ключ можно проверить только на занятость. Чужое тело остаётся за охватом.
    internal static Task<bool> IdTakenAsync(WorkDbContext db, Guid id, CancellationToken ct) =>
        db.Set<UnlistedReport>().AnyAsync(r => r.Id == id, ct);

    internal Task<string?> AppliedOperationAsync(FieldDeviceAccess access, Guid id, Guid changeId, CancellationToken ct) =>
        db.Set<UnlistedReportChange>().AsNoTracking()
            .Where(c => c.ReportId == id && c.ChangeId == changeId && Own(access).Any(r => r.Id == c.ReportId))
            .Select(c => c.Operation).SingleOrDefaultAsync(ct);

    internal async Task<IQueryable<UnlistedReport>> OfficeAsync(ModuleReader reader, CancellationToken ct, bool includeBound = false)
    {
        var pending = db.Set<UnlistedReport>().Where(r => r.SubmittedAt != null);
        if (!includeBound) pending = pending.Where(r => r.BoundReportId == null);
        if (!reader.Allows(WorkModule.ModuleCode) || reader.UserId is not { } userId)
            return pending.Where(_ => false);
        if (reader.Allows(WorkModule.UnlistedRead)) return pending;
        if (!reader.Allows(WorkModule.ReportReview) || await employees.OfAccountAsync(userId, ct) is not { Archived: false } manager)
            return pending.Where(_ => false);

        var managed = db.Assignments.Where(a => a.Kind == AssignmentKind.Manager && a.EmployeeId == manager.Id);
        var siteIds = await managed.Select(a => a.ConstructionId).Distinct().ToArrayAsync(ct);
        if (siteIds.Length == 0) return pending.Where(_ => false);
        var existing = await constructions.ExistingIdsAsync(siteIds, ct);
        var employedFrom = manager.EmployedFrom;
        var employedTo = manager.EmployedTo;
        return pending.Where(report =>
            (employedFrom == null || report.Date >= employedFrom) && (employedTo == null || report.Date < employedTo)
            && managed.Any(m => existing.Contains(m.ConstructionId) && m.DateFrom <= report.Date
                && (m.DateTo == null || m.DateTo >= report.Date)
                && db.Assignments.Any(a => a.ConstructionId == m.ConstructionId && a.EmployeeId == report.EmployeeId
                    && a.Kind == AssignmentKind.Installer && a.DateFrom <= report.Date && a.DateTo >= report.Date)));
    }

    internal Task<Guid[]> InstallerSitesAsync(UnlistedReport report, CancellationToken ct) => db.Assignments.AsNoTracking()
        .Where(a => a.Kind == AssignmentKind.Installer && a.EmployeeId == report.EmployeeId
            && a.DateFrom <= report.Date && a.DateTo >= report.Date)
        .Select(a => a.ConstructionId).Distinct().ToArrayAsync(ct);
}
