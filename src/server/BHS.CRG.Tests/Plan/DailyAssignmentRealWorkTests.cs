using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Modules.Exchange;
using BHS.CRG.Modules.Plan;
using BHS.CRG.Modules.Work;
using BHS.CRG.Modules.Work.Data;
using BHS.CRG.Tests.Integration;
using BHS.CRG.Tests.Work;
using static BHS.CRG.Tests.Integration.ReportWorld;

namespace BHS.CRG.Tests.Plan;

public sealed class DailyAssignmentRealWorkHost : AssignmentHost
{
    protected override string ModuleCode => "plan,work";
    protected override string DatabaseSuffix => "daily_real_work";
}

public sealed class DailyAssignmentRealWorkTests(DailyAssignmentRealWorkHost host)
    : IClassFixture<DailyAssignmentRealWorkHost>
{
    [Fact]
    public async Task Подача_резервирует_работу_возврат_освобождает_а_приёмка_считает_действующий_объём()
    {
        var (world, manager, installer, workId) = await SeedAsync();
        var reportId = Guid.NewGuid();
        var lineId = Guid.NewGuid();
        var path = $"/api/work/reports/{reportId}";
        var graphs = await manager.GetFromJsonAsync<JsonElement>($"{ScheduleScenario.Root}?constructionId={world.SiteA}");
        var schedule = Assert.Single(graphs.EnumerateArray());
        var opened = await manager.GetFromJsonAsync<JsonElement>(ScheduleScenario.ScheduleUrl(schedule));
        var scheduledWork = Assert.Single(ScheduleScenario.Works(opened));
        var employee = scheduledWork.GetProperty("employeeIds")[0].GetGuid();
        var decision = $"/api/work/daily-assignments/sites/{world.SiteA}/employees/{employee}/dates/{Day16}/schedule-works/{workId}";
        _ = await SuccessAsync(PutAsync(manager, decision, "0", new { plannedVolume = 80m }));
        _ = await SuccessAsync(PutAsync(manager, ScheduleScenario.WorkUrl(schedule, scheduledWork),
            ReviewWorld.Version(scheduledWork),
            new { volume = 80m, start = "2026-11-17", end = "2026-11-20", employeeIds = new[] { employee } }));
        var savedDay = await installer.GetFromJsonAsync<JsonElement>($"/api/work/daily-assignments/mine?date={Day16}");
        Assert.Equal(80m, savedDay.GetProperty("items")[0].GetProperty("employees")[0]
            .GetProperty("items")[0].GetProperty("plannedVolume").GetDecimal());
        object Body(decimal volume, bool includeSource) => new
        {
            id = reportId, constructionId = world.SiteA, date = Day16, shift = "day", hours = 8, changeId = Guid.NewGuid(),
            lines = new[]
            {
                new
                {
                    id = lineId, workTypeId = world.WorkType, unitId = world.Unit, volume,
                    assignmentScheduleWorkId = includeSource ? (Guid?)workId : null,
                },
            },
        };

        using var created = await installer.PostAsJsonAsync("/api/work/reports", Body(80m, true));
        created.EnsureSuccessStatusCode();
        var draft = await JsonAsync(created);
        Assert.True(draft.GetProperty("lines")[0].TryGetProperty("dailyAssignmentId", out _));
        Assert.Equal(80m, (await TomorrowAsync(world, manager)).GetProperty("available").GetDecimal());

        var submitted = await SuccessAsync(SubmissionTests.SubmitAsync(installer, path, ReviewWorld.Version(draft), ReviewWorld.Evening16));
        Assert.Equal("pending", (await TomorrowAsync(world, manager)).GetProperty("state").GetString());
        var installerTomorrow = await installer.GetFromJsonAsync<JsonElement>("/api/work/daily-assignments/mine?date=2026-11-17");
        var tomorrow = installerTomorrow.GetProperty("items")[0].GetProperty("employees")[0];
        Assert.Empty(tomorrow.GetProperty("items").EnumerateArray());

        var returned = await SuccessAsync(ReviewWorld.ReturnAsync(manager, reportId, ReviewWorld.Version(submitted), "Уточнить объём"));
        Assert.Equal(80m, (await TomorrowAsync(world, manager)).GetProperty("available").GetDecimal());

        var edited = await SuccessAsync(PutAsync(installer, path, ReviewWorld.Version(returned), Body(65m, false)));
        var resubmitted = await SuccessAsync(SubmissionTests.SubmitAsync(installer, path, ReviewWorld.Version(edited), ReviewWorld.Evening16));
        _ = await SuccessAsync(ReviewWorld.AcceptAsync(manager, reportId, ReviewWorld.Version(resubmitted)));
        var balance = await TomorrowAsync(world, manager);
        Assert.Equal(65m, balance.GetProperty("accepted").GetDecimal());
        Assert.Equal(0m, balance.GetProperty("submitted").GetDecimal());
        Assert.Equal(15m, balance.GetProperty("available").GetDecimal());
    }

    [Fact]
    public async Task Старый_отчёт_зачитывается_один_раз_и_закрывает_работу_при_приёмке()
    {
        var (world, manager, installer, workId) = await SeedAsync();
        var reportId = Guid.NewGuid();
        var lineId = Guid.NewGuid();
        var path = $"/api/work/reports/{reportId}";
        var draft = await SuccessAsync(installer.PostAsJsonAsync("/api/work/reports",
            world.Draft(reportId, world.SiteA, lineId: lineId, volume: 80m)));
        var submitted = await SuccessAsync(SubmissionTests.SubmitAsync(installer, path, ReviewWorld.Version(draft), ReviewWorld.Evening16));
        var accepted = await SuccessAsync(ReviewWorld.AcceptAsync(manager, reportId, ReviewWorld.Version(submitted)));
        Assert.Equal(0m, (await TomorrowAsync(world, manager)).GetProperty("accepted").GetDecimal());

        var credit = $"/api/work/daily-assignments/credits/reports/{reportId}/lines/{lineId}/works/{workId}";
        var version = ReviewWorld.Version(accepted);
        Assert.Equal(HttpStatusCode.Forbidden, (await PutAsync(installer, credit, version, new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await PutAsync(manager, credit, ReviewWorld.Version(draft), new { })).StatusCode);
        var first = await SuccessAsync(PutAsync(manager, credit, version, new { }));
        var repeated = await SuccessAsync(PutAsync(manager, credit, version, new { }));
        Assert.Equal(first.GetProperty("creditedAt").GetString(), repeated.GetProperty("creditedAt").GetString());
        var balance = await TomorrowAsync(world, manager);
        Assert.Equal(80m, balance.GetProperty("accepted").GetDecimal());
        Assert.Equal("completed", balance.GetProperty("state").GetString());
    }

    [Fact]
    public async Task Бригадный_итог_засчитывается_единожды_после_однозначной_привязки()
    {
        var (world, manager, lead, workId) = await SeedAsync();
        var (otherEmployee, other) = await world.InstallerAsync("Второй монтажник");
        await world.Assignments.AssignedAsync(otherEmployee, world.SiteA, AssignmentKind.Installer,
            "2026-10-01", "2026-11-30");

        async Task<(Guid Report, Guid Line, string Version)> SubmitCrewAsync(HttpClient client, string role)
        {
            var report = Guid.NewGuid();
            var line = Guid.NewGuid();
            var draft = await SuccessAsync(client.PostAsJsonAsync("/api/work/reports", new
            {
                id = report, constructionId = world.SiteA, date = Day16, shift = "day", hours = 8,
                lines = new[]
                {
                    new { id = line, workTypeId = world.WorkType, unitId = world.Unit, volume = 80m, isCrew = true, crewRole = role },
                },
            }));
            var submitted = await SuccessAsync(SubmissionTests.SubmitAsync(client, $"/api/work/reports/{report}",
                ReviewWorld.Version(draft), ReviewWorld.Evening16));
            return (report, line, ReviewWorld.Version(submitted)!);
        }

        var a = await SubmitCrewAsync(lead, "lead");
        var b = await SubmitCrewAsync(other, "member");
        var crew = await SuccessAsync(manager.GetAsync($"{CrewWorld.Path}?constructionId={world.SiteA}&from={Day16}&to={Day16}"));
        var group = Assert.Single(crew.GetProperty("items").EnumerateArray());
        var groupId = group.GetProperty("id").GetGuid();
        _ = await SuccessAsync(CrewWorld.ApproveAsync(manager, groupId, ReviewWorld.Version(group), total: 80m));
        string CreditPath(Guid report, Guid line) =>
            $"/api/work/daily-assignments/credits/reports/{report}/lines/{line}/works/{workId}";
        _ = await SuccessAsync(PutAsync(manager, CreditPath(a.Report, a.Line), a.Version, new { }));
        var ambiguous = await TomorrowAsync(world, manager);
        Assert.True(ambiguous.GetProperty("needsCrewReview").GetBoolean());
        Assert.Equal(0m, ambiguous.GetProperty("submitted").GetDecimal());
        _ = await SuccessAsync(PutAsync(manager, CreditPath(b.Report, b.Line), b.Version, new { }));
        var pending = await TomorrowAsync(world, manager);
        Assert.Equal(80m, pending.GetProperty("submitted").GetDecimal());
        Assert.Equal("pending", pending.GetProperty("state").GetString());
        _ = await SuccessAsync(ReviewWorld.AcceptAsync(manager, a.Report, a.Version));
        _ = await SuccessAsync(ReviewWorld.AcceptAsync(manager, b.Report, b.Version));
        var completed = await TomorrowAsync(world, manager);
        Assert.Equal(80m, completed.GetProperty("accepted").GetDecimal());
        Assert.Equal(0m, completed.GetProperty("submitted").GetDecimal());
    }

    private async Task<(ReportWorld World, HttpClient Manager, HttpClient Installer, Guid WorkId)> SeedAsync()
    {
        var world = new ReportWorld(host);
        await world.SeedAsync();
        var (_, manager) = await world.ManagerAsync("Менеджер", world.SiteA,
            WorkModule.Assign, WorkModule.CrewApprove, PlanModule.ScheduleRead, PlanModule.ScheduleEdit);
        var employee = await world.EmployeeAsync("Монтажник");
        var (account, installer) = await world.Assignments.UserAsync("Монтажник",
            WorkModule.ReportOwn, IDailyAssignmentSchedules.OwnPermission);
        await world.Assignments.LinkAsync(employee, account);
        await world.Assignments.AssignedAsync(employee, world.SiteA, AssignmentKind.Installer, "2026-10-01", "2026-11-30");
        var schedule = await SuccessAsync(manager.PostAsJsonAsync(ScheduleScenario.Root, new
        {
            constructionId = world.SiteA, creationKey = Guid.NewGuid(), name = "Работы на неделю",
        }));
        var work = await SuccessAsync(manager.PostAsJsonAsync($"{ScheduleScenario.ScheduleUrl(schedule)}/works", new
        {
            workTypeId = world.WorkType,
            work = new { start = Day16, end = "2026-11-20", volume = 80m, employeeIds = new[] { employee } },
        }));
        return (world, manager, installer, ScheduleScenario.Id(work));
    }

    private static async Task<JsonElement> TomorrowAsync(ReportWorld world, HttpClient manager)
    {
        var site = await manager.GetFromJsonAsync<JsonElement>($"/api/work/daily-assignments/sites/{world.SiteA}?date=2026-11-17");
        return Assert.Single(site.GetProperty("workBalances").EnumerateArray());
    }

    private static async Task<JsonElement> SuccessAsync(Task<HttpResponseMessage> response)
    {
        using var actual = await response;
        Assert.True(actual.IsSuccessStatusCode, await actual.Content.ReadAsStringAsync());
        return await JsonAsync(actual);
    }
}
