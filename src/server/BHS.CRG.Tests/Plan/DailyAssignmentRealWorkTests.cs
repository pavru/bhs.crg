using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Modules.Exchange;
using BHS.CRG.Modules.Plan;
using BHS.CRG.Modules.Work;
using BHS.CRG.Modules.Work.Data;
using BHS.CRG.Tests.Integration;
using BHS.CRG.Tests.Work;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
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
    public async Task Полевой_перенос_работы_без_офисной_учётной_записи_после_смены_источника()
    {
        var world = new ReportWorld(host);
        await world.SeedAsync();
        using var manager = (await world.ManagerAsync("Менеджер", world.SiteA, WorkModule.Assign,
            WorkModule.DevicesManage, PlanModule.ScheduleRead, PlanModule.ScheduleEdit)).Client;
        using var phone = host.CreateClient();
        var employee = await world.EmployeeAsync("Монтажник без офисной записи");
        var other = await world.EmployeeAsync("Другой монтажник");
        await world.Assignments.AssignedAsync(employee, world.SiteA, AssignmentKind.Installer, "2026-10-01", "2026-11-30");
        await world.Assignments.AssignedAsync(other, world.SiteA, AssignmentKind.Installer, "2026-10-01", "2026-11-30");
        var (schedule, workId) = await CreateScheduleAsync(world, manager, employee, "Первый график");
        var (replacement, _) = await CreateScheduleAsync(world, manager, other, "Другой график");
        await FieldReportClient.ConnectAsync(manager, phone, employee);
        var source = $"/api/work/daily-assignments/sites/{world.SiteA}/source";
        const string assignments = $"/api/field/v1/daily-assignments?date={Day16}";
        var chosen = await SuccessAsync(PutAsync(manager, $"{source}/{schedule}", "0", new { }));
        var issued = await SuccessAsync(phone.GetAsync(assignments));
        var own = Assert.Single(Assert.Single(issued.GetProperty("items").EnumerateArray()).GetProperty("items").EnumerateArray());
        Assert.Equal(workId, own.GetProperty("scheduleWorkId").GetGuid());
        var proof = own.GetProperty("assignmentProof").GetString();
        await SuccessAsync(PutAsync(manager, $"{source}/{replacement}", ReviewWorld.Version(chosen), new { }));
        var refreshed = await SuccessAsync(phone.GetAsync(assignments));
        Assert.Empty(Assert.Single(refreshed.GetProperty("items").EnumerateArray()).GetProperty("items").EnumerateArray());

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/field/v1/assignment-reports")
        {
            Content = JsonContent.Create(new
            {
                id = Guid.NewGuid(), changeId = Guid.NewGuid(), constructionId = world.SiteA, date = Day16, hours = 8,
                lines = new[] { new { id = Guid.NewGuid(), workTypeId = world.WorkType, unitId = world.Unit,
                    volume = 65m, assignmentScheduleWorkId = workId, assignmentProof = proof } },
            }),
        };
        request.Headers.Add("X-Field-Version-Code",
            WorkModule.MinimumFieldSenderVersionCode.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var delivered = await SuccessAsync(phone.SendAsync(request));
        var line = Assert.Single(delivered.GetProperty("lines").EnumerateArray());
        Assert.Equal(workId, line.GetProperty("assignment").GetProperty("scheduleWorkId").GetGuid());
        Assert.Equal(65m, line.GetProperty("volume").GetDecimal());
    }

    [Fact]
    public async Task Менеджер_выбирает_график_и_задания_формируются_из_сохранённого_источника()
    {
        var (world, manager, installer, originalWorkId) = await SeedAsync();
        var employee = (await OwnEmployeeAsync(installer, Day16)).GetProperty("employeeId").GetGuid();
        var (alternativeScheduleId, alternativeWorkId) = await CreateScheduleAsync(world, manager, employee, "Второй график");
        var sitePath = $"/api/work/daily-assignments/sites/{world.SiteA}";
        var dayPath = $"{sitePath}?date={Day16}";
        var before = await SuccessAsync(manager.GetAsync(dayPath));
        var beforeSource = before.GetProperty("source");
        Assert.Equal("choose", beforeSource.GetProperty("state").GetString());
        Assert.Equal("0", ReviewWorld.Version(beforeSource));
        Assert.Empty(Assert.Single(before.GetProperty("employees").EnumerateArray()).GetProperty("items").EnumerateArray());
        Assert.Empty((await OwnEmployeeAsync(installer, Day16)).GetProperty("items").EnumerateArray());

        var options = beforeSource.GetProperty("options").EnumerateArray().Select(ScheduleScenario.Id).ToArray();
        Assert.Equal(2, options.Length);
        Assert.Contains(alternativeScheduleId, options);
        var selectedScheduleId = options[1];
        var selectedWorkId = selectedScheduleId == alternativeScheduleId ? alternativeWorkId : originalWorkId;
        var choice = await SuccessAsync(PutAsync(manager, $"{sitePath}/source/{selectedScheduleId}",
            ReviewWorld.Version(beforeSource), new { }));

        var after = await SuccessAsync(manager.GetAsync(dayPath));
        var savedSource = after.GetProperty("source");
        Assert.Equal("ready", savedSource.GetProperty("state").GetString());
        Assert.Equal(selectedScheduleId, savedSource.GetProperty("configuredId").GetGuid());
        Assert.Equal(selectedScheduleId, savedSource.GetProperty("scheduleId").GetGuid());
        Assert.NotEqual("0", ReviewWorld.Version(savedSource));
        Assert.Equal(ReviewWorld.Version(choice), ReviewWorld.Version(savedSource));
        var managerEmployee = Assert.Single(after.GetProperty("employees").EnumerateArray());
        var managerRow = Assert.Single(managerEmployee.GetProperty("items").EnumerateArray());
        Assert.Equal(selectedWorkId, managerRow.GetProperty("scheduleWorkId").GetGuid());
        Assert.Equal(selectedWorkId, (await OwnRowAsync(installer, Day16)).GetProperty("scheduleWorkId").GetGuid());
    }

    [Fact]
    public async Task Перенос_в_отчёт_не_ждёт_замок_назначений_стройки()
    {
        var (world, _, installer, workId) = await SeedAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkDbContext>();
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.LockSiteAsync(world.SiteA, CancellationToken.None);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var draft = await SuccessAsync(installer.PostAsJsonAsync("/api/work/reports",
            LinkedDraft(world, Guid.NewGuid(), workId), timeout.Token));
        Assert.NotEqual(Guid.Empty, draft.GetProperty("lines")[0].GetProperty("dailyAssignmentId").GetGuid());
    }

    [Fact]
    public async Task Менеджер_и_монтажник_параллельно_закрепляют_одну_строку()
    {
        var (world, manager, installer, workId) = await SeedAsync();
        var before = await OwnRowAsync(installer, Day16);
        Assert.Equal("0", before.GetProperty("version").GetString());
        var employee = (await OwnEmployeeAsync(installer, Day16)).GetProperty("employeeId").GetGuid();
        var decision = DecisionPath(world, employee, Day16, workId);
        var managerWrite = PutAsync(manager, decision, "0", new { plannedVolume = 80m });
        var installerWrite = installer.PostAsJsonAsync("/api/work/reports", LinkedDraft(world, Guid.NewGuid(), workId));
        await Task.WhenAll(managerWrite, installerWrite);
        using var managerResult = await managerWrite;
        var draft = await SuccessAsync(installerWrite);
        Assert.Contains(managerResult.StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.Conflict });

        var row = await OwnRowAsync(installer, Day16);
        Assert.Equal(row.GetProperty("id").GetGuid(), draft.GetProperty("lines")[0].GetProperty("dailyAssignmentId").GetGuid());
        if (managerResult.StatusCode == HttpStatusCode.OK)
        {
            Assert.Equal(row.GetProperty("id").GetGuid(), (await JsonAsync(managerResult)).GetProperty("id").GetGuid());
            Assert.Equal(80m, row.GetProperty("plannedVolume").GetDecimal());
        }
    }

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
        var decision = DecisionPath(world, employee, Day16, workId);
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
        var reserved = await TomorrowAsync(world, manager);
        Assert.Equal("pending", reserved.GetProperty("state").GetString());
        Assert.Equal("м", reserved.GetProperty("unitName").GetString());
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

        var a = await SubmitCrewAsync(world, lead, "lead");
        var b = await SubmitCrewAsync(world, other, "member");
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

    [Fact]
    public async Task Общий_резерв_и_приёмка_бригады_видны_без_зачёта_личных_объёмов()
    {
        var (world, manager, lead, workId) = await SeedAsync();
        var (otherEmployee, other) = await ScheduleInstallerAsync(world, "Второй монтажник");
        var leadEmployee = (await OwnEmployeeAsync(lead, Day16)).GetProperty("employeeId").GetGuid();
        var graphs = await manager.GetFromJsonAsync<JsonElement>($"{ScheduleScenario.Root}?constructionId={world.SiteA}");
        var schedule = Assert.Single(graphs.EnumerateArray());
        var opened = await manager.GetFromJsonAsync<JsonElement>(ScheduleScenario.ScheduleUrl(schedule));
        var work = Assert.Single(ScheduleScenario.Works(opened));
        _ = await SuccessAsync(PutAsync(manager, ScheduleScenario.WorkUrl(schedule, work), ReviewWorld.Version(work),
            new { volume = 80m, start = Day16, end = "2026-11-20", employeeIds = new[] { leadEmployee, otherEmployee } }));
        foreach (var employee in new[] { leadEmployee, otherEmployee })
            _ = await SuccessAsync(PutAsync(manager, DecisionPath(world, employee, Day16, workId), "0", new { plannedVolume = 80m }));

        var first = await SubmitCrewAsync(world, lead, "lead", workId);
        var second = await SubmitCrewAsync(world, other, "member", workId);
        var crew = await SuccessAsync(manager.GetAsync($"{CrewWorld.Path}?constructionId={world.SiteA}&from={Day16}&to={Day16}"));
        var group = Assert.Single(crew.GetProperty("items").EnumerateArray());
        _ = await SuccessAsync(CrewWorld.ApproveAsync(manager, group.GetProperty("id").GetGuid(),
            ReviewWorld.Version(group), total: 80m));
        await AssertStatesAsync("pending");
        Assert.Equal("pending", (await TomorrowAsync(world, manager)).GetProperty("state").GetString());

        _ = await SuccessAsync(ReviewWorld.AcceptAsync(manager, first.Report, first.Version));
        _ = await SuccessAsync(ReviewWorld.AcceptAsync(manager, second.Report, second.Version));
        await AssertStatesAsync("completed");
        var balance = await TomorrowAsync(world, manager);
        Assert.Equal(80m, balance.GetProperty("accepted").GetDecimal());
        Assert.Equal(0m, balance.GetProperty("available").GetDecimal());
        Assert.Empty((await OwnEmployeeAsync(other, "2026-11-17")).GetProperty("items").EnumerateArray());

        async Task AssertStatesAsync(string scheduleWorkState)
        {
            var site = await manager.GetFromJsonAsync<JsonElement>($"/api/work/daily-assignments/sites/{world.SiteA}?date={Day16}");
            var managerRows = site.GetProperty("employees").EnumerateArray()
                .SelectMany(e => e.GetProperty("items").EnumerateArray()).ToArray();
            Assert.Equal(2, managerRows.Length);
            foreach (var row in managerRows.Concat([await OwnRowAsync(lead, Day16), await OwnRowAsync(other, Day16)]))
            {
                Assert.Equal("assigned", row.GetProperty("state").GetString());
                Assert.Equal(scheduleWorkState, row.GetProperty("scheduleWorkState").GetString());
            }
        }
    }

    private async Task<(ReportWorld World, HttpClient Manager, HttpClient Installer, Guid WorkId)> SeedAsync()
    {
        var world = new ReportWorld(host);
        await world.SeedAsync();
        var (_, manager) = await world.ManagerAsync("Менеджер", world.SiteA,
            WorkModule.Assign, WorkModule.CrewApprove, PlanModule.ScheduleRead, PlanModule.ScheduleEdit);
        var (employee, installer) = await ScheduleInstallerAsync(world, "Монтажник");
        var (_, workId) = await CreateScheduleAsync(world, manager, employee, "Работы на неделю");
        return (world, manager, installer, workId);
    }

    private static async Task<(Guid ScheduleId, Guid WorkId)> CreateScheduleAsync(
        ReportWorld world, HttpClient manager, Guid employee, string name)
    {
        var schedule = await SuccessAsync(manager.PostAsJsonAsync(ScheduleScenario.Root, new
        {
            constructionId = world.SiteA, creationKey = Guid.NewGuid(), name,
        }));
        var work = await SuccessAsync(manager.PostAsJsonAsync($"{ScheduleScenario.ScheduleUrl(schedule)}/works", new
        {
            workTypeId = world.WorkType,
            work = new { start = Day16, end = "2026-11-20", volume = 80m, employeeIds = new[] { employee } },
        }));
        return (ScheduleScenario.Id(schedule), ScheduleScenario.Id(work));
    }

    private static async Task<(Guid Employee, HttpClient Client)> ScheduleInstallerAsync(ReportWorld world, string name)
    {
        var employee = await world.EmployeeAsync(name);
        var (account, installer) = await world.Assignments.UserAsync(name,
            WorkModule.ReportOwn, IDailyAssignmentSchedules.OwnPermission);
        await world.Assignments.LinkAsync(employee, account);
        await world.Assignments.AssignedAsync(employee, world.SiteA, AssignmentKind.Installer, "2026-10-01", "2026-11-30");
        return (employee, installer);
    }

    private static object LinkedDraft(ReportWorld world, Guid report, Guid? work, Guid? line = null, string? crewRole = null) =>
        new
        {
            id = report, constructionId = world.SiteA, date = Day16, shift = "day", hours = 8,
            lines = new[]
            {
                new
                {
                    id = line ?? Guid.NewGuid(), workTypeId = world.WorkType, unitId = world.Unit, volume = 80m,
                    assignmentScheduleWorkId = work, isCrew = crewRole is not null, crewRole,
                },
            },
        };

    private static async Task<(Guid Report, Guid Line, string Version)> SubmitCrewAsync(
        ReportWorld world, HttpClient client, string role, Guid? work = null)
    {
        var report = Guid.NewGuid();
        var line = Guid.NewGuid();
        var draft = await SuccessAsync(client.PostAsJsonAsync("/api/work/reports", LinkedDraft(world, report, work, line, role)));
        var submitted = await SuccessAsync(SubmissionTests.SubmitAsync(client, $"/api/work/reports/{report}",
            ReviewWorld.Version(draft), ReviewWorld.Evening16));
        return (report, line, ReviewWorld.Version(submitted)!);
    }

    private static string DecisionPath(ReportWorld world, Guid employee, string date, Guid work) =>
        $"/api/work/daily-assignments/sites/{world.SiteA}/employees/{employee}/dates/{date}/schedule-works/{work}";

    private static async Task<JsonElement> OwnEmployeeAsync(HttpClient installer, string date)
    {
        var own = await installer.GetFromJsonAsync<JsonElement>($"/api/work/daily-assignments/mine?date={date}");
        var site = Assert.Single(own.GetProperty("items").EnumerateArray());
        return Assert.Single(site.GetProperty("employees").EnumerateArray());
    }

    private static async Task<JsonElement> OwnRowAsync(HttpClient installer, string date) =>
        Assert.Single((await OwnEmployeeAsync(installer, date)).GetProperty("items").EnumerateArray());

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
