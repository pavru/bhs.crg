using System.Net;
using System.Net.Http.Json;
using BHS.CRG.Modules.Work;
using BHS.CRG.Modules.Work.Data;
using static BHS.CRG.Tests.Integration.ReportWorld;

namespace BHS.CRG.Tests.Integration;

[Collection(AssignmentHost.Collection)]
public sealed class DailyAssignmentReportLinkTests(AssignmentHost host)
{
    [Fact]
    public async Task Совместимый_старый_запрос_сохраняет_связь_а_перенос_отчёта_на_другую_дату_её_снимает()
    {
        var world = new ReportWorld(host);
        await world.SeedAsync();
        var (_, manager) = await world.ManagerAsync("Менеджер", world.SiteA, WorkModule.Assign);
        var (employee, installer) = await world.InstallerAsync("Монтажник");
        await world.Assignments.AssignedAsync(employee, world.SiteA, AssignmentKind.Installer, "2026-10-01", "2026-11-30");
        var rowId = Guid.NewGuid();
        var assignPath = $"/api/work/daily-assignments/sites/{world.SiteA}/employees/{employee}/dates/{Day16}/manual/{rowId}";
        using var assignment = await PutAsync(manager, assignPath, "0", new { workTypeId = world.WorkType, plannedVolume = 65m });
        assignment.EnsureSuccessStatusCode();

        var id = Guid.NewGuid();
        var line = Guid.NewGuid();
        object Body(string date, params (Guid LineId, Guid? AssignmentId)[] rows) => new
        {
            id, constructionId = world.SiteA, date, shift = "day", hours = 8, changeId = Guid.NewGuid(),
            lines = rows.Select(pair => new
            {
                id = pair.LineId, workTypeId = world.WorkType, unitId = world.Unit, volume = 65m,
                dailyAssignmentId = pair.AssignmentId,
            }),
        };
        const string reports = "/api/work/reports";
        const string otherDate = "2026-11-17";
        var path = $"{reports}/{id}";
        using var incompatible = await installer.PostAsJsonAsync(reports, Body(otherDate, (line, rowId)));
        Assert.Equal(HttpStatusCode.BadRequest, incompatible.StatusCode);
        using var duplicate = await installer.PostAsJsonAsync(reports, Body(Day16, (line, rowId), (Guid.NewGuid(), rowId)));
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

        using var created = await installer.PostAsJsonAsync(reports, Body(Day16, (line, rowId)));
        created.EnsureSuccessStatusCode();
        var first = await JsonAsync(created);
        Assert.Equal(rowId, first.GetProperty("lines")[0].GetProperty("dailyAssignmentId").GetGuid());
        var version = first.GetProperty("version").GetString();
        using var unchanged = await PutAsync(installer, path, version, Body(Day16, (line, null)));
        unchanged.EnsureSuccessStatusCode();
        var kept = await JsonAsync(unchanged);
        Assert.Equal(rowId, kept.GetProperty("lines")[0].GetProperty("dailyAssignmentId").GetGuid());

        using var moved = await PutAsync(installer, path, kept.GetProperty("version").GetString(), Body(otherDate, (line, null)));
        moved.EnsureSuccessStatusCode();
        Assert.False((await JsonAsync(moved)).GetProperty("lines")[0].TryGetProperty("dailyAssignmentId", out _));

        id = Guid.NewGuid();
        using var replacement = await installer.PostAsJsonAsync(reports, Body(Day16, (Guid.NewGuid(), rowId)));
        replacement.EnsureSuccessStatusCode();
        using var submitted = await SubmissionTests.SubmitAsync(installer, $"{reports}/{id}",
            ReviewWorld.Version(await JsonAsync(replacement)), ReviewWorld.Evening16);
        submitted.EnsureSuccessStatusCode();
        using var accepted = await ReviewWorld.AcceptAsync(manager, id, ReviewWorld.Version(await JsonAsync(submitted)));
        accepted.EnsureSuccessStatusCode();
        var own = await installer.GetFromJsonAsync<System.Text.Json.JsonElement>(
            $"/api/work/daily-assignments/mine?date={Day16}");
        var item = own.GetProperty("items")[0].GetProperty("employees")[0].GetProperty("items")[0];
        Assert.Equal("completed", item.GetProperty("state").GetString());
    }
}
