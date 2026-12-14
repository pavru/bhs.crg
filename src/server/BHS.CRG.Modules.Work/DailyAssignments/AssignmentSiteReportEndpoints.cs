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
        mine.MapGet("/site-reports/{reportId:guid}/lines/{lineId:guid}/materials", SavedMaterialsAsync);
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
        var reportShift = Report.ParseShift(shift);
        var id = await reads.KeyHolderAsync(me, site, date, reportShift, Guid.Empty, ct);
        var existing = id is { } known ? await reads.FindAsync(viewer, known, ct) : null;
        if (!contour.Assigned && contour.Rows.Count == 0 && existing?.HasExtraAssignmentScope != true)
            throw new NotFoundException("Нет доступного задания этой стройки на выбранную дату.");
        var construction = await AssignmentEndpoints.SiteAsync(constructions, site, ct);
        var rows = contour.Rows.Count > 0
            ? await assignments.ExtraRowsAsync(construction, date, me, ct)
            : [];
        var savedLines = existing is null ? [] : await links.SavedExtraLinesAsync(existing, ct);
        var kinds = await AssignmentWorkKind.ReadAsync(workTypes,
            rows.Select(row => row.WorkTypeId).Concat(savedLines.Select(line => line.WorkTypeId!.Value)), ct);
        return Results.Ok(new
        {
            constructionId = site, construction.Name, date, shift = Report.ShiftCode(reportShift),
            restricted = !contour.Assigned, items = rows, kinds = kinds.Values,
            savedMaterialLineIds = savedLines.Where(line => kinds.GetValueOrDefault(line.WorkTypeId!.Value)?.RequiresMaterials == true)
                .Select(line => line.Id).ToArray(),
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
        return await MaterialChoicesAsync(row.WorkTypeId!.Value, q, types, catalog, ct);
    });

    private static Task<IResult> SavedMaterialsAsync(Guid reportId, Guid lineId, string? q,
        IModuleUser user, IModuleEmployees employees, IModuleWorkTypes types, IModuleCatalog catalog,
        ReportReads reads, DailyAssignmentReportLinks links, CancellationToken ct) => ReportRefusals.RunAsync(async () =>
    {
        var me = await ReportEndpoints.MeAsync(user, employees, ct);
        var report = await reads.FindAsync(ReportViewer.Own(me), reportId, ct)
            ?? throw new NotFoundException("Отчёт недоступен.");
        var line = (await links.SavedExtraLinesAsync(report, ct)).SingleOrDefault(item => item.Id == lineId)
            ?? throw new NotFoundException("Строка отчёта по разовому заданию недоступна.");
        return await MaterialChoicesAsync(line.WorkTypeId!.Value, q, types, catalog, ct);
    });

    private static async Task<IResult> MaterialChoicesAsync(Guid workTypeId, string? q,
        IModuleWorkTypes types, IModuleCatalog catalog, CancellationToken ct)
    {
        var kinds = await types.GetAsync([workTypeId], ct);
        if (kinds?.SingleOrDefault()?.RequiresMaterials != true)
            throw new NotFoundException("Для работы задания не требуется выбор материала.");
        const int limit = 100;
        var found = await ReportEntryCatalog.SearchMaterialsAsync(catalog, q?.Trim(), limit + 1, ct);
        return Results.Ok(new
        {
            items = found?.Items.Take(limit).Select(m => new { m.Id, name = m.DisplayName }).ToArray(),
            more = found?.Items.Count > limit,
        });
    }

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
