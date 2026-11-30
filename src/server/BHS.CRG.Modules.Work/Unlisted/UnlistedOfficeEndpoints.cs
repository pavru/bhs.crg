using BHS.CRG.Domain.Common;
using BHS.CRG.Modules.Access;
using BHS.CRG.Modules.Ports;
using BHS.CRG.Modules.Work.Access;
using BHS.CRG.Modules.Work.Data;
using BHS.CRG.Modules.Work.Endpoints;
using BHS.CRG.Modules.Work.Photos;
using BHS.CRG.Modules.Work.Review;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Modules.Work.Unlisted;

internal static class UnlistedOfficeEndpoints
{
    internal const string Path = "/api/work/review/unlisted";

    internal static void Map(IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup(Path).WithTags("Отчёты без стройки")
            .RequireAuthorization(AppPolicies.AnyPermission(WorkModule.ReportReview, WorkModule.UnlistedRead));
        group.MapGet("", ListAsync);
        group.MapGet("/{id:guid}", GetAsync);
        group.MapGet("/{id:guid}/photos/{photoId:guid}", OriginalAsync);
        group.MapGet("/{id:guid}/photos/{photoId:guid}/preview", PhotoPreviewAsync);
        group.MapGet("/{id:guid}/preview", PreviewAsync).RequireAuthorization(AppPolicies.Permission(WorkModule.ReportReview));
        group.MapPost("/{id:guid}/bind", BindAsync).RequireAuthorization(AppPolicies.Permission(WorkModule.ReportReview));
    }

    private static Task<IResult> ListAsync(Guid? employeeId, DateOnly? from, DateOnly? to, int? offset, int? limit,
        IModuleReaders readers, UnlistedAccess access, IModuleEmployees employees, CancellationToken ct) =>
        ReportRefusals.RunAsync(async () =>
        {
            var skip = offset ?? 0;
            var take = limit ?? ReviewQueue.DefaultLimit;
            if (skip < 0 || take is < 1 or > ReviewQueue.MaxLimit || from > to)
                throw new InvalidRequestException("Проверьте границы дат и страницы очереди.");
            var reader = await readers.ForRequestAsync(ct);
            var rows = await access.OfficeAsync(reader, ct);
            if (employeeId is { } person) rows = rows.Where(r => r.EmployeeId == person);
            if (from is { } first) rows = rows.Where(r => r.Date >= first);
            if (to is { } last) rows = rows.Where(r => r.Date <= last);
            var page = await rows.AsNoTracking().OrderByDescending(r => r.SubmittedAt).ThenBy(r => r.Id)
                .Skip(skip).Take(take + 1).Select(r => new
                {
                    Report = r,
                    Version = EF.Property<uint>(r, WorkDbContext.RowVersion),
                }).ToListAsync(ct);
            var ids = page.Take(take).Select(r => r.Report.EmployeeId).Distinct().ToArray();
            var people = (await employees.GetAsync(ids, ct) ?? []).ToDictionary(p => p.Id, p => p.FullName);
            return Results.Ok(new
            {
                Items = page.Take(take).Select(row => Header(row.Report, UnlistedDelivery.Version(row.Version),
                    people.GetValueOrDefault(row.Report.EmployeeId))), Offset = skip, Limit = take, More = page.Count > take,
            });
        });

    private static Task<IResult> GetAsync(Guid id, IModuleReaders readers, UnlistedAccess access, WorkDbContext db,
        IModuleEmployees employees, IModuleConstructions constructions, ManagerSites managerSites,
        IModuleWorkTypes workTypes, IModuleUnits units, IModuleCatalog catalog, CancellationToken ct) =>
        ReportRefusals.RunAsync(async () =>
        {
            var reader = await readers.ForRequestAsync(ct);
            var visible = await access.OfficeAsync(reader, ct);
            var report = await visible.SingleOrDefaultAsync(r => r.Id == id, ct);
            if (report is null) throw new NotFoundException(ReportDesk.NotFoundText);
            var person = (await employees.GetAsync([report.EmployeeId], ct))?.FirstOrDefault();
            var sites = Array.Empty<ModuleConstruction>();
            if (reader.Allows(WorkModule.ReportReview))
            {
                var reach = await managerSites.ReachAsync(reader, ct);
                sites = (await constructions.ListAsync(ct))
                    .Where(site => reach.Kind == ModuleReachKind.All || reach.Sites.Contains(site.Id)).ToArray();
            }
            return Results.Ok(new
            {
                Header = Header(report, db.VersionOf(report), person?.FullName),
                Report = UnlistedPayload.Body(report, db.VersionOf(report), stored: await access.StoredPhotosAsync(report, ct)),
                Targets = sites.Select(site => new { site.Id, site.Name, site.Sections, site.TimeZoneId }),
                Labels = await UnlistedLabels.ReadAsync(UnlistedPayload.Lines(report).Select(l => (l.Values.WorkTypeId, l.Values.UnitId,
                    l.Values.Materials.Select(m => m.NomenclatureId).OfType<Guid>())), workTypes, units, catalog, ct),
            });
        });

    private static Task<IResult> OriginalAsync(Guid id, Guid photoId, HttpContext http, IModuleReaders readers,
        UnlistedAccess access, LinePhotos photos, CancellationToken ct) => OpenPhotoAsync(id, photoId, false, http, readers, access, photos, ct);

    private static Task<IResult> PhotoPreviewAsync(Guid id, Guid photoId, HttpContext http, IModuleReaders readers,
        UnlistedAccess access, LinePhotos photos, CancellationToken ct) => OpenPhotoAsync(id, photoId, true, http, readers, access, photos, ct);

    private static Task<IResult> OpenPhotoAsync(Guid id, Guid photoId, bool preview, HttpContext http, IModuleReaders readers,
        UnlistedAccess access, LinePhotos photos, CancellationToken ct) => ReportRefusals.RunAsync(async () =>
    {
        var path = await access.OfficePhotoPathAsync(await readers.ForRequestAsync(ct), id, photoId, preview, ct);
        return await photos.OpenPathAsync(path, http, ct);
    });

    private static object Header(UnlistedReport report, string version, string? employeeName) => new
    {
        report.Id, report.EmployeeId, EmployeeName = employeeName, UnlistedSiteName = report.SiteName, report.Date,
        Shift = Report.ShiftCode(report.Shift), report.Hours, report.SubmittedAt, Version = version,
    };

    private static Task<IResult> PreviewAsync(Guid id, Guid constructionId, IModuleReaders readers,
        UnlistedBindingPreview preview, CancellationToken ct) => ReportRefusals.RunAsync(async () =>
        Results.Ok(await preview.GetAsync(await readers.ForRequestAsync(ct), id, constructionId, ct)));

    private static Task<IResult> BindAsync(Guid id, UnlistedBindingRequest body, HttpRequest request, IModuleReaders readers,
        UnlistedBindingWriter writer, CancellationToken ct) => ReportRefusals.RunAsync(async () =>
        await writer.ConfirmAsync(await readers.ForRequestAsync(ct), id, body, request, ct));
}
