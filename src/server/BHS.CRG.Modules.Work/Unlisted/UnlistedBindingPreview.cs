using System.Data;
using BHS.CRG.Domain.Common;
using BHS.CRG.Modules.Access;
using BHS.CRG.Modules.Ports;
using BHS.CRG.Modules.Work.Access;
using BHS.CRG.Modules.Work.Closing;
using BHS.CRG.Modules.Work.Data;
using BHS.CRG.Modules.Work.Endpoints;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Modules.Work.Unlisted;

internal sealed class UnlistedBindingPreview(WorkDbContext db, UnlistedAccess access, ReportReads reports,
    ManagerSites managerSites, IModuleConstructions constructions, ReportPeriods periods, IModuleEmployees employees,
    ReportViews views, IModuleWorkTypes workTypes, IModuleUnits units, IModuleCatalog catalog)
{
    internal async Task<object> GetAsync(ModuleReader reader, Guid id, Guid constructionId, CancellationToken ct)
    {
        await using var snapshot = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var source = await SourceAsync(reader, id, ct);
        var (viewer, site) = await TargetAsync(reader, constructionId, ct);
        var target = await MatchingAsync(viewer, source, site.Id, ct);
        var periodClosed = ReportPeriods.IsClosed(await periods.CurrentAsync(ct), site.Id, source.Date);
        var hidden = IsHidden(reader, viewer, target);
        var lineKeys = UnlistedPayload.Lines(source).Select(l => (l.Values.WorkTypeId, l.Values.UnitId,
            l.Values.Materials.Select(m => m.NomenclatureId).OfType<Guid>()));
        if (!hidden && target is not null)
            lineKeys = lineKeys.Concat(target.Lines.Select(l => (WorkTypeId: l.WorkTypeId!.Value, UnitId: l.UnitId!.Value, l.Materials.Select(m => m.NomenclatureId))));

        return new
        {
            Source = UnlistedPayload.Body(source, db.VersionOf(source)),
            Site = new { site.Id, site.Name, site.Sections, site.TimeZoneId },
            PeriodClosed = periodClosed,
            Match = target is not null,
            HiddenDraft = hidden,
            AutoSubmitAt = hidden ? target?.WindowEndsAt : null,
            NeedsReacceptance = target?.Status == ReportStatus.Accepted,
            HoursDiffer = !hidden && target is not null && target.Hours != source.Hours,
            Target = !hidden && target is not null ? await views.OneAsync(viewer, target, ct: ct) : null,
            Labels = await UnlistedLabels.ReadAsync(lineKeys, workTypes, units, catalog, ct),
        };
    }

    internal async Task<UnlistedReport> SourceAsync(ModuleReader reader, Guid id, CancellationToken ct, bool includeBound = false)
    {
        if (!reader.Allows(WorkModule.ReportReview)) throw new ForbiddenException("Нужно право приёмки отчётов.");
        var visible = await access.OfficeAsync(reader, ct, includeBound);
        return await visible.SingleOrDefaultAsync(r => r.Id == id, ct) ?? throw new NotFoundException(ReportDesk.NotFoundText);
    }

    internal async Task<(ReportViewer Viewer, ModuleConstruction Site)> TargetAsync(ModuleReader reader, Guid id, CancellationToken ct)
    {
        var reach = await managerSites.ReachAsync(reader, ct);
        if (!reach.Covers(id, own: false)) throw new NotFoundException(ReportDesk.SiteNotYours);
        var site = (await constructions.ListAsync(ct)).SingleOrDefault(s => s.Id == id)
            ?? throw new NotFoundException(ReportDesk.SiteNotYours);
        var own = reader.Allows(WorkModule.ReportOwn) && reader.UserId is { } userId
            ? (await employees.OfAccountAsync(userId, ct))?.Id : null;
        return (ReportViewer.Of(reach, own), site);
    }

    internal async Task<Report?> MatchingAsync(ReportViewer viewer, UnlistedReport source, Guid site, CancellationToken ct) =>
        await reports.KeyHolderAsync(source.EmployeeId, site, source.Date, source.Shift, Guid.Empty, ct) is { } id
            ? await reports.FindAsync(viewer, id, ct) : null;

    internal static bool IsHidden(ModuleReader reader, ReportViewer viewer, Report? target) =>
        target is not null && !ReportReads.ContentVisible(target, viewer, reader.UserId);
}
