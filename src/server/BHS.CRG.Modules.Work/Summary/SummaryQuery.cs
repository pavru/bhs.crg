using BHS.CRG.Domain.Common;
using BHS.CRG.Modules.Access;
using BHS.CRG.Modules.Ports;
using BHS.CRG.Modules.Tables;
using BHS.CRG.Modules.Work.Data;
using BHS.CRG.Modules.Work.Tables;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Modules.Work.Summary;

internal sealed record SummaryConstruction(Guid Id, string Name);

internal sealed record SummaryEmployeeHours(
    Guid EmployeeId, string EmployeeName, decimal ConstructionHours, decimal NonProjectHours, decimal TotalHours);

internal sealed record SummaryPage(
    IReadOnlyList<DateOnly> Days, IReadOnlyList<SummaryRow> Rows, IReadOnlyList<SummaryConstruction> Constructions,
    string Boundary, string BoundaryOutcome, string? Reason, int Total, int Offset, int Limit,
    IReadOnlyList<SummaryEmployeeHours> EmployeeHours);

internal sealed class SummaryQuery(
    WorkDbContext db, ReportReads reads, WorkTableReaders readers, IModuleConstructions constructions,
    IModuleEmployees employees, IModuleClock clock, IModuleInstanceIdentity instance)
{
    internal async Task<SummaryPage> ReadAsync(
        ModuleReader reader, DateOnly[] days, Guid? filter, int offset, int limit, CancellationToken ct)
    {
        var access = await readers.ResolveAsync(reader, ct);
        var viewer = access.Viewer;
        var now = clock.UtcNow();
        // Право на внепроектную приёмку открывает сводку, но не чтение строек.
        // Расширять охват по work.sites.all можно лишь после проверки этого чтения.
        var canReadSites = reader.Allows(WorkModule.ReportReview) || reader.Allows(WorkModule.ReportRead);
        var known = canReadSites ? await constructions.ListAsync(ct) : [];
        var managed = known.Where(site => viewer.Reach.Covers(site.Id, own: false)).Select(site => site.Id).ToHashSet();
        var from = days[0];
        var to = days[^1];
        var own = viewer.EmployeeId;
        var outside = own is null ? [] : known.Select(site => site.Id).Where(id => !managed.Contains(id)).ToArray();
        var ownSites = outside.Length == 0 ? [] : await reads.SummaryOwnSitesAsync(viewer, from, to, outside, ct);
        var available = known.Where(site => managed.Contains(site.Id) || ownSites.Contains(site.Id)).ToArray();
        if (filter is { } siteId && !available.Any(site => site.Id == siteId))
            throw new NotFoundException("Стройка не найдена.");

        var wanted = available.Where(site => filter is null || filter == site.Id).Select(site => site.Id).ToArray();
        var reports = wanted.Length == 0 ? [] : await reads.SummaryAsync(viewer, from, to, wanted, ct);
        var managedIds = wanted.Where(managed.Contains).ToArray();
        // За пределами управляемых строек назначения объясняют только строки собственных отчётов.
        var ownSiteIds = reports.Select(r => r.ConstructionId).Where(id => !managed.Contains(id)).Distinct().ToArray();
        var assignments = await db.Assignments.AsNoTracking()
            .Where(a => a.Kind == AssignmentKind.Installer && a.DateFrom <= to && a.DateTo >= from)
            .Where(a => managedIds.Contains(a.ConstructionId)
                || (a.EmployeeId == own && ownSiteIds.Contains(a.ConstructionId)))
            .ToListAsync(ct);

        var pairs = reports.Select(r => (r.EmployeeId, r.ConstructionId))
            .Union(assignments.Select(a => (a.EmployeeId, a.ConstructionId))).ToArray();
        // Полный охват строек не требует идентификатора сотрудника, но он нужен для своих часов вне проекта.
        var outsideReach = reader.Allows(WorkModule.ReportRead) || reader.Allows(WorkModule.NonProjectReview)
            ? ModuleReach.All : ModuleReach.Own;
        var outsideOwner = reader.Allows(WorkModule.ReportOwn) ? access.EmployeeId : null;
        var acceptedOutside = filter is not null ? [] : await reads.NonProjectAcceptedHoursAsync(
            ReportViewer.Of(outsideReach, outsideOwner) with { IsNonProject = true }, from, to, ct);
        var peopleIds = pairs.Select(p => p.EmployeeId).Union(acceptedOutside.Keys).ToArray();
        var people = peopleIds.Length == 0 ? [] : await employees.GetAsync(peopleIds, ct) ?? [];
        var personById = people.ToDictionary(p => p.Id);
        var rowSites = pairs.Select(p => p.ConstructionId).ToHashSet();
        var siteById = new Dictionary<Guid, SummarySite>();
        foreach (var site in known.Where(site => rowSites.Contains(site.Id)))
        {
            if (await clock.SiteDateOfAsync(site.Id, now, ct) is { } today)
                siteById.Add(site.Id, new(site.Id, site.Name, site.TimeZoneId, today));
        }

        var periods = assignments.ToLookup(a => (a.EmployeeId, a.ConstructionId));
        var reportRows = reports.ToLookup(r => (r.EmployeeId, r.ConstructionId));
        var visiblePairs = pairs.Where(p => siteById.ContainsKey(p.ConstructionId))
            .OrderBy(p => personById.GetValueOrDefault(p.EmployeeId)?.FullName ?? SummaryLayout.UnknownEmployee,
                StringComparer.CurrentCulture).ThenBy(p => p.EmployeeId)
            .ThenBy(p => siteById[p.ConstructionId].Name, StringComparer.CurrentCulture).ThenBy(p => p.ConstructionId)
            .ToArray();
        var pagePairs = visiblePairs.Skip(offset).Take(limit).ToArray();
        var ids = pagePairs.Select(p => p.EmployeeId).Distinct().ToArray();
        var contacts = await ContactsAsync(ids, ct);
        var rows = pagePairs.Select(p =>
            SummaryLayout.Row(p.EmployeeId, personById.GetValueOrDefault(p.EmployeeId), siteById[p.ConstructionId],
                days, periods[p], reportRows[p], now) with
            {
                Contact = contacts.TryGetValue(p.EmployeeId, out var contact)
                    ? new("known", contact)
                    : new(),
            }).ToArray();
        var choices = available.Select(s => new SummaryConstruction(s.Id, s.Name)).ToArray();
        var outcome = access.Outcome;
        var constructionHours = reports.Where(r => r.Status == ReportStatus.Accepted && r.Hours.HasValue)
            .GroupBy(r => r.EmployeeId).ToDictionary(g => g.Key, g => g.Sum(r => r.Hours!.Value));
        var employeeHours = constructionHours.Keys.Union(acceptedOutside.Keys)
            .Select(id =>
            {
                var onSite = constructionHours.GetValueOrDefault(id);
                var nonProject = acceptedOutside.GetValueOrDefault(id);
                return new SummaryEmployeeHours(id, personById.GetValueOrDefault(id)?.FullName ?? SummaryLayout.UnknownEmployee,
                    onSite, nonProject, onSite + nonProject);
            })
            .OrderBy(x => x.EmployeeName, StringComparer.CurrentCulture).ThenBy(x => x.EmployeeId).ToArray();
        return new(days, rows, choices, canReadSites ? Boundary(outcome) : "внепроектные отчёты",
            canReadSites ? outcome.Code : "nonproject", outcome.Reason, visiblePairs.Length, offset, limit, employeeHours);
    }

    private async Task<Dictionary<Guid, DateTimeOffset>> ContactsAsync(Guid[] ids, CancellationToken ct)
    {
        if (ids.Length == 0) return [];
        var instanceId = await instance.ReadAsync(ct);
        var observations =
            from session in db.DeviceSessions
            join observation in db.DeviceObservations on session.Id equals observation.DeviceId
            where session.InstanceId == instanceId && ids.Contains(session.EmployeeId)
            select new { session.EmployeeId, observation.LastContactAt };
        return await observations.GroupBy(o => o.EmployeeId)
            .Select(group => new { EmployeeId = group.Key, LastContactAt = group.Max(o => o.LastContactAt) })
            .ToDictionaryAsync(row => row.EmployeeId, row => row.LastContactAt, ct);
    }

    private static string Boundary(ModuleTableOutcome outcome) => outcome.Code switch
    {
        "all" => "все стройки",
        "own" => "ваши отчёты",
        WorkTables.OwnAndSites => $"ваши отчёты и отчёты ваших строек ({outcome.Sites})",
        WorkTables.NotAssigned => "отчёты ваших строек (0)",
        _ => $"отчёты ваших строек ({outcome.Sites})",
    };
}
