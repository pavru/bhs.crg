using BHS.CRG.Domain.Common;
using BHS.CRG.Modules.Ports;
using BHS.CRG.Modules.Work.Closing;
using BHS.CRG.Modules.Work.Data;
using BHS.CRG.Modules.Work.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace BHS.CRG.Modules.Work.DailyAssignments;

internal static class AssignmentSiteReportEndpoints
{
    private const string Path = "/api/work/daily-assignments/mine/site-reports";

    internal static void Map(RouteGroupBuilder group)
    {
        var mine = group.MapGroup("/mine").RequireAuthorization(AppPolicies.Permission(WorkModule.ReportOwn));
        mine.MapGet("/site-report-context", ContextAsync);
        mine.MapGet("/site-report-materials/{assignment:guid}", MaterialsAsync);
        mine.MapPut("/site-reports/{id:guid}", SaveAsync);
    }

    private static Task<IResult> ContextAsync(Guid site, DateOnly date, string? shift, IModuleUser user,
        IModuleEmployees employees, IModuleConstructions constructions, DailyAssignmentReader assignments,
        DailyAssignmentReportLinks links, ReportReads reads, ReportViews views, ReportPeriods periods, IModuleWorkTypes workTypes,
        CancellationToken ct) => ReportRefusals.RunAsync(async () =>
    {
        var me = await ReportEndpoints.MeAsync(user, employees, ct);
        var viewer = ReportViewer.Own(me);
        var contour = await links.ContextAsync(me, site, date, ct);
        if (!contour.Assigned && contour.Rows.Count == 0)
            throw new NotFoundException("Нет доступного задания этой стройки на выбранную дату.");
        var construction = await AssignmentEndpoints.SiteAsync(constructions, site, ct);
        var rows = contour.Assigned || contour.Rows.Count > 0
            ? await assignments.ExtraRowsAsync(construction, date, me, ct)
            : [];
        var kinds = await AssignmentWorkKind.ReadAsync(workTypes, rows, ct);
        var id = await reads.KeyHolderAsync(me, site, date, Report.ParseShift(shift), Guid.Empty, ct);
        var existing = id is { } known ? await reads.FindAsync(viewer, known, ct) : null;
        return Results.Ok(new
        {
            constructionId = site, construction.Name, date, shift = Report.ShiftCode(Report.ParseShift(shift)),
            restricted = !contour.Assigned, items = rows, kinds = kinds.Values,
            periodClosed = ReportPeriods.IsClosed(await periods.CurrentAsync(ct), site, date),
            report = existing is null ? null : await views.OneAsync(viewer, existing, ct: ct),
        });
    });

    private static Task<IResult> MaterialsAsync(Guid assignment, Guid site, DateOnly date, string? q,
        IModuleUser user, IModuleEmployees employees, IModuleWorkTypes types, IModuleCatalog catalog,
        DailyAssignmentReportLinks links, CancellationToken ct) => ReportRefusals.RunAsync(async () =>
    {
        var me = await ReportEndpoints.MeAsync(user, employees, ct);
        var context = await links.ContextAsync(me, site, date, ct);
        var row = context.Rows.SingleOrDefault(r => r.Id == assignment)
            ?? throw new NotFoundException("Задание недоступно.");
        var kinds = await types.GetAsync([row.WorkTypeId], ct);
        if (kinds?.SingleOrDefault()?.RequiresMaterials != true)
            throw new NotFoundException("Для работы задания не требуется выбор материала.");
        const int limit = 100;
        var found = await ReportEntryCatalog.SearchMaterialsAsync(catalog, q?.Trim(), limit + 1, ct);
        return Results.Ok(new
        {
            items = found?.Items.Take(limit).Select(m => new { m.Id, name = m.DisplayName }).ToArray(),
            more = found?.Items.Count > limit,
        });
    });

    private static Task<IResult> SaveAsync(Guid id, ReportRequest body, HttpRequest request,
        IModuleUser user, IModuleEmployees employees, ReportDesk desk, CancellationToken ct) =>
        ReportRefusals.RunAsync(async () =>
        {
            var me = await ReportEndpoints.MeAsync(user, employees, ct);
            if ((body.EmployeeId is { } employee && employee != me) || (body.Id is { } named && named != id))
                throw new InvalidRequestException("Идентификаторы отчёта и сотрудника должны совпадать.");
            var viewer = ReportViewer.Own(me) with { ExtraAssignmentWrite = true };
            var seen = SeenVersions.Required(request, "отчёта");
            return seen == "0"
                ? await desk.CreateAsync(Path, viewer, me, body with { Id = id }, enteredBy: null, ct)
                : await desk.ChangeAsync(viewer, id, body, request, ct);
        });
}
