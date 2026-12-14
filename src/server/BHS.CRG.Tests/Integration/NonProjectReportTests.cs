using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Application.Documents;
using BHS.CRG.Domain.Objects;
using BHS.CRG.Modules.Work;
using BHS.CRG.Modules.Work.Data;
using Microsoft.Extensions.DependencyInjection;
using static BHS.CRG.Tests.Integration.ReportWorld;

namespace BHS.CRG.Tests.Integration;

[Collection(AssignmentHost.Collection)]
public sealed partial class NonProjectReportTests(AssignmentHost host)
{
    private const string Root = "/api/work/nonproject";

    [Fact]
    public async Task Выполнение_видно_выдавшему_а_отчёт_и_журнал_видны_принимающему()
    {
        var world = new ReportWorld(host);
        await world.SeedAsync();
        var (_, manager) = await world.ManagerAsync("Первый менеджер", world.SiteA, WorkModule.NonProjectAssign);
        var (_, other) = await world.ManagerAsync("Второй менеджер", world.SiteA, WorkModule.NonProjectAssign);
        var (_, reviewer) = await world.ManagerAsync("Принимающий", world.SiteA, WorkModule.NonProjectReview, WorkModule.ReportRead);
        var (employee, installer) = await world.InstallerAsync("Сотрудник без стройки");
        var firstId = Guid.NewGuid();
        var otherId = Guid.NewGuid();
        var first = new { employeeId = employee, date = Day16, workTypeId = world.WorkType };
        var free = new { employeeId = employee, date = Day16, description = "Склад" };
        using var missing = await PutAsync(manager, $"{Root}/assignments/{firstId}", null, first);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        using var issue = await PutAsync(manager, $"{Root}/assignments/{firstId}", "0", first);
        var task = await ReadAsync(issue, HttpStatusCode.OK);
        using var issueOther = await PutAsync(other, $"{Root}/assignments/{otherId}", "0", free);
        issueOther.EnsureSuccessStatusCode();

        var mine = await installer.GetFromJsonAsync<JsonElement>($"{Root}/assignments/mine?date={Day16}");
        Assert.Equal(2, mine.GetProperty("items").GetArrayLength());
        using var denied = await PostAsync(other, $"{Root}/assignments/{firstId}/cancel", Version(task), null);
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);

        var id = Guid.NewGuid();
        var path = $"{Root}/reports/{id}";
        var change = Guid.NewGuid();
        var body = new
        {
            date = Day16, shift = "day", hours = 2m, changeId = change,
            lines = new object[]
            {
                new { id = Guid.NewGuid(), workTypeId = world.WorkType, dailyAssignmentId = firstId },
                new { id = Guid.NewGuid(), description = "Склад", dailyAssignmentId = otherId },
                new { id = Guid.NewGuid(), description = "Своя работа" },
            },
        };
        using var made = await PutAsync(installer, path, "0", body);
        var draft = await ReadAsync(made, HttpStatusCode.Created);
        using var duplicate = await PutAsync(installer, $"{Root}/reports/{Guid.NewGuid()}", "0", body);
        Assert.Equal(id, (await ReadAsync(duplicate, HttpStatusCode.Conflict)).GetProperty("existingId").GetGuid());
        using var replayed = await PutAsync(installer, path, "0", body);
        Assert.True((await ReadAsync(replayed, HttpStatusCode.OK)).GetProperty("replayed").GetBoolean());
        Assert.Equal(HttpStatusCode.NotFound, (await reviewer.GetAsync(path)).StatusCode);

        using var submitted = await PostAsync(installer, $"{path}/submit", Version(draft), new { changeId = Guid.NewGuid() });
        var pending = await ReadAsync(submitted, HttpStatusCode.OK);
        using var noHours = await PutAsync(installer, path, Version(pending), new
        {
            body.date, body.shift, hours = (decimal?)null, changeId = Guid.NewGuid(), body.lines,
        });
        Assert.Equal(HttpStatusCode.BadRequest, noHours.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.GetAsync($"{path}/journal")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(manager, $"{path}/accept", Version(pending), null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await installer.GetAsync($"/api/work/reports/{id}")).StatusCode);
        var queue = await reviewer.GetFromJsonAsync<JsonElement>($"{Root}/reports/queue");
        Assert.Equal(3, Assert.Single(queue.GetProperty("items").EnumerateArray()).GetProperty("lines").GetArrayLength());
        Assert.Equal(HttpStatusCode.OK, (await reviewer.GetAsync($"{path}/journal")).StatusCode);

        using var accepted = await PostAsync(reviewer, $"{path}/accept", Version(pending), null);
        Assert.Equal("accepted", (await ReadAsync(accepted, HttpStatusCode.OK)).GetProperty("status").GetString());
        var listing = await manager.GetFromJsonAsync<JsonElement>($"{Root}/assignments?date={Day16}");
        var result = Assert.Single(listing.GetProperty("items").EnumerateArray());
        Assert.Equal(firstId, result.GetProperty("id").GetGuid());
        Assert.Equal(1, result.GetProperty("acceptedFacts").GetInt32());
        Assert.Equal("м", result.GetProperty("unitName").GetString());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("acceptedVolume").ValueKind);
        Assert.False(result.TryGetProperty("hours", out _));

        await world.Assignments.AssignedAsync(employee, world.SiteA, AssignmentKind.Installer, Day16, Day16);
        var siteReportId = Guid.NewGuid();
        using var site = await installer.PostAsJsonAsync("/api/work/reports", world.Draft(siteReportId, world.SiteA, hours: 6));
        var siteDraft = await ReadAsync(site, HttpStatusCode.Created);
        using var siteSubmit = await PostAsync(installer, $"/api/work/reports/{siteReportId}/submit", Version(siteDraft), null);
        using var siteAccept = await PostAsync(reviewer, $"/api/work/reports/{siteReportId}/accept",
            Version(await ReadAsync(siteSubmit, HttpStatusCode.OK)), null);
        siteAccept.EnsureSuccessStatusCode();

        var summary = await reviewer.GetFromJsonAsync<JsonElement>($"/api/work/summary?from={Day16}&to={Day16}");
        var hours = Assert.Single(summary.GetProperty("employeeHours").EnumerateArray());
        Assert.Equal(6m, hours.GetProperty("constructionHours").GetDecimal());
        Assert.Equal(2m, hours.GetProperty("nonProjectHours").GetDecimal());
        Assert.Equal(8m, hours.GetProperty("totalHours").GetDecimal());
        var restricted = await manager.GetFromJsonAsync<JsonElement>($"/api/work/summary?from={Day16}&to={Day16}");
        Assert.Equal(6m, Assert.Single(restricted.GetProperty("employeeHours").EnumerateArray()).GetProperty("totalHours").GetDecimal());

        var (_, outside) = await world.Assignments.UserAsync("Только вне проекта", WorkModule.NonProjectReview, WorkModule.SitesAll);
        var url = $"/api/work/summary?from={Day16}&to={Day16}";
        var limited = await outside.GetFromJsonAsync<JsonElement>(url);
        Assert.Equal("nonproject", limited.GetProperty("boundaryOutcome").GetString());
        Assert.Empty(limited.GetProperty("rows").EnumerateArray());
        Assert.Empty(limited.GetProperty("constructions").EnumerateArray());
        Assert.Equal(0, limited.GetProperty("total").GetInt32());
        var allowed = Assert.Single(limited.GetProperty("employeeHours").EnumerateArray());
        Assert.Equal(0m, allowed.GetProperty("constructionHours").GetDecimal());
        Assert.Equal(2m, allowed.GetProperty("totalHours").GetDecimal());
        using var filtered = await outside.GetAsync($"{url}&construction={world.SiteA}");
        Assert.Equal(HttpStatusCode.NotFound, filtered.StatusCode);
    }

    [Fact]
    public async Task Сверка_читает_текущие_единицы_по_точным_видам_в_своём_охвате()
    {
        var world = new ReportWorld(host);
        await world.SeedAsync();
        var (_, reviewer) = await world.Assignments.UserAsync("Принимающий сверку", WorkModule.NonProjectReview);
        var (_, reader) = await world.Assignments.UserAsync("Читатель отчётов", WorkModule.ReportRead);
        var (_, installer) = await world.InstallerAsync("Монтажник со сверкой");
        var catalog = $"{Root}/reports/catalog/work-types";
        var exact = $"{catalog}?id={world.WorkType}&id={Guid.NewGuid()}&q=нет-такой-работы";
        foreach (var allowed in new[] { reviewer, installer })
        {
            var result = await allowed.GetFromJsonAsync<JsonElement>(exact);
            var work = Assert.Single(result.GetProperty("items").EnumerateArray());
            Assert.Equal(world.WorkType, work.GetProperty("id").GetGuid());
            Assert.Equal(world.Unit, work.GetProperty("unitId").GetGuid());
        }
        using var denied = await reader.GetAsync(exact);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var search = await installer.GetAsync(catalog);
        search.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Новая_правка_после_потери_ответа_создания_возвращает_свой_id_для_сверки()
    {
        var world = new ReportWorld(host);
        await world.SeedAsync();
        var (_, installer) = await world.InstallerAsync("Монтажник");
        var id = Guid.NewGuid();
        var path = $"{Root}/reports/{id}";
        var lines = new[] { new { id = Guid.NewGuid(), description = "Склад" } };
        object Draft(int hours) => new { date = Day16, shift = "day", hours, lines, changeId = Guid.NewGuid() };

        var body = Draft(2);
        using var first = await PutAsync(installer, path, "0", body);
        var original = await ReadAsync(first, HttpStatusCode.Created);
        using var retry = await PutAsync(installer, path, "0", body);
        Assert.True((await ReadAsync(retry, HttpStatusCode.OK)).GetProperty("replayed").GetBoolean());
        using var changed = await PutAsync(installer, path, "0", Draft(3));
        var conflict = await ReadAsync(changed, HttpStatusCode.Conflict);
        Assert.Equal("version-conflict", conflict.GetProperty("code").GetString());
        Assert.Equal(id, conflict.GetProperty("existingId").GetGuid());
        var saved = await installer.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal(Version(original), Version(saved));
        Assert.Equal(2m, saved.GetProperty("hours").GetDecimal());
    }

    [Fact]
    public async Task Подача_устаревшей_версии_после_чужой_подачи_отличается_от_повтора()
    {
        var world = new ReportWorld(host);
        await world.SeedAsync();
        var (_, installer) = await world.InstallerAsync("Монтажник");
        var path = $"{Root}/reports/{Guid.NewGuid()}";
        var lines = new[] { new { id = Guid.NewGuid(), description = "Склад" } };
        object Draft(int hours) => new { date = Day16, shift = "day", hours, lines, changeId = Guid.NewGuid() };

        using var first = await PutAsync(installer, path, "0", Draft(2));
        var original = Version(await ReadAsync(first, HttpStatusCode.Created));
        using var second = await PutAsync(installer, path, original, Draft(3));
        var edited = Version(await ReadAsync(second, HttpStatusCode.OK));
        var action = new { changeId = Guid.NewGuid() };
        using var sent = await PostAsync(installer, path + "/submit", edited, action);
        var submitted = await ReadAsync(sent, HttpStatusCode.OK);

        using var stale = await PostAsync(installer, path + "/submit", original, new { changeId = Guid.NewGuid() });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using var retry = await PostAsync(installer, path + "/submit", edited, action);
        var replay = await ReadAsync(retry, HttpStatusCode.OK);
        Assert.True(replay.GetProperty("replayed").GetBoolean());
        Assert.Equal(Version(submitted), Version(replay));
        Assert.Equal(3m, replay.GetProperty("hours").GetDecimal());
    }

    [Fact]
    public async Task Все_стройки_сохраняют_свои_часы_вне_проекта_и_не_раскрывают_чужие()
    {
        var world = new ReportWorld(host);
        await world.SeedAsync();
        var (employee, manager) = await world.ManagerAsync("Монтажник и менеджер", world.SiteA,
            WorkModule.SitesAll, WorkModule.ReportOwn, WorkModule.Assign);
        var (_, other) = await world.InstallerAsync("Другой монтажник");
        var (_, reviewer) = await world.ManagerAsync("Принимающий", world.SiteA, WorkModule.NonProjectReview);
        await world.Assignments.AssignedAsync(employee, world.SiteB, AssignmentKind.Installer, Day16, Day16);
        var (_, siteReviewer) = await world.ManagerAsync("Менеджер Б", world.SiteB);
        var site = Guid.NewGuid();
        var sitePath = $"/api/work/reports/{site}";
        using var created = await manager.PostAsJsonAsync("/api/work/reports", world.Draft(site, world.SiteB, hours: 6));
        using var submit = await PostAsync(manager, sitePath + "/submit", Version(await ReadAsync(created, HttpStatusCode.Created)), null);
        using var accept = await PostAsync(siteReviewer, sitePath + "/accept", Version(await ReadAsync(submit, HttpStatusCode.OK)), null);
        accept.EnsureSuccessStatusCode();

        foreach (var (client, hours) in new[] { (manager, 2), (other, 3) })
        {
            var path = $"{Root}/reports/{Guid.NewGuid()}";
            using var draft = await PutAsync(client, path, "0", new
            {
                date = Day16, shift = "day", hours, changeId = Guid.NewGuid(),
                lines = new[] { new { id = Guid.NewGuid(), description = "Склад" } },
            });
            using var pending = await PostAsync(client, path + "/submit", Version(await ReadAsync(draft, HttpStatusCode.Created)), null);
            using var accepted = await PostAsync(reviewer, path + "/accept", Version(await ReadAsync(pending, HttpStatusCode.OK)), null);
            accepted.EnsureSuccessStatusCode();
        }

        var summary = await manager.GetFromJsonAsync<JsonElement>($"/api/work/summary?from={Day16}&to={Day16}");
        var row = Assert.Single(summary.GetProperty("employeeHours").EnumerateArray());
        Assert.Equal(employee, row.GetProperty("employeeId").GetGuid());
        Assert.Equal(6m, row.GetProperty("constructionHours").GetDecimal());
        Assert.Equal(2m, row.GetProperty("nonProjectHours").GetDecimal());
        Assert.Equal(8m, row.GetProperty("totalHours").GetDecimal());
    }

    [Fact]
    public async Task Перевыдача_атомарна_и_повтор_не_создаёт_третье_задание()
    {
        var world = new ReportWorld(host);
        await world.SeedAsync();
        var (_, manager) = await world.ManagerAsync("Менеджер", world.SiteA, WorkModule.NonProjectAssign);
        var (employee, installer) = await world.InstallerAsync("Монтажник");
        var old = Guid.NewGuid();
        var path = $"{Root}/assignments/{old}";
        using var created = await PutAsync(manager, path, "0", new { employeeId = employee, date = Day16, description = "Склад" });
        var original = await ReadAsync(created, HttpStatusCode.OK);
        var seen = Version(original);
        object Replace(Guid id, string description) => new { id, assignment = new { employeeId = employee, date = Day16, description } };
        var first = Replace(Guid.NewGuid(), "Инструмент");
        var second = Replace(Guid.NewGuid(), "Возвраты");
        var attempts = await Task.WhenAll(PostAsync(manager, path + "/replace", seen, first),
            PostAsync(manager, path + "/replace", seen, second));
        var winner = Assert.Single(attempts, x => x.StatusCode == HttpStatusCode.OK);
        Assert.Single(attempts, x => x.StatusCode == HttpStatusCode.Conflict);
        var issued = await ReadAsync(winner, HttpStatusCode.OK);
        var replay = await PostAsync(manager, path + "/replace", seen, winner == attempts[0] ? first : second);
        Assert.Equal(issued.GetProperty("id").GetGuid(), (await ReadAsync(replay, HttpStatusCode.OK)).GetProperty("id").GetGuid());
        var listing = await installer.GetFromJsonAsync<JsonElement>($"{Root}/assignments/mine?date={Day16}");
        var rows = listing.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(2, rows.Length);
        Assert.Equal(old, Assert.Single(rows, r => r.GetProperty("cancelled").GetBoolean()).GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task Перевыдача_в_новой_единице_сохраняет_исходную_работу_и_повтор_после_смены_справочника()
    {
        var world = new ReportWorld(host);
        await world.SeedAsync();
        var (_, manager) = await world.ManagerAsync("Менеджер", world.SiteA, WorkModule.NonProjectAssign, CorePermissions.WorkTypesEdit);
        var (employee, installer) = await world.InstallerAsync("Монтажник");
        var old = Guid.NewGuid();
        var path = $"{Root}/assignments/{old}";
        using var created = await PutAsync(manager, path, "0", new { employeeId = employee, date = Day16, workTypeId = world.WorkType });
        var original = await ReadAsync(created, HttpStatusCode.OK);
        var seen = Version(original);
        var seed = new WorkTypeSeed(host);
        var previous = (await seed.SendAsync(new GetCommonDataEntryQuery(world.Unit)))!;
        var next = await seed.RecordAsync(previous.CompositeTypeId, "шт");
        async Task ChangeUnitAsync(DomainObject unit)
        {
            var work = (await seed.SendAsync(new GetCommonDataEntryQuery(world.WorkType)))!;
            using var changed = await PutAsync(manager, $"/api/work-types/{work.Id}", work.Version, new
            {
                displayName = work.DisplayName,
                data = WorkTypeSeed.WorkTypeData("01.02", work.DisplayName!, unit),
            });
            await ReadAsync(changed, HttpStatusCode.OK);
        }

        await ChangeUnitAsync(next);
        var reportPath = $"{Root}/reports/{Guid.NewGuid()}";
        using var facts = await PutAsync(installer, reportPath, "0", new
        {
            date = Day16, shift = "day", hours = 2m, changeId = Guid.NewGuid(),
            lines = new object[]
            {
                new { id = Guid.NewGuid(), workTypeId = world.WorkType, unitId = previous.Id, dailyAssignmentId = old, volume = 5m },
                new { id = Guid.NewGuid(), workTypeId = world.WorkType, unitId = next.Id, volume = 3m },
            },
        });
        var factLines = (await ReadAsync(facts, HttpStatusCode.Created)).GetProperty("lines").EnumerateArray().ToArray();
        Assert.Equal(previous.Id, factLines[0].GetProperty("unitId").GetGuid());
        Assert.Equal(old, factLines[0].GetProperty("dailyAssignmentId").GetGuid());
        Assert.Equal(5m, factLines[0].GetProperty("volume").GetDecimal());
        Assert.Equal(next.Id, factLines[1].GetProperty("unitId").GetGuid());
        Assert.Equal(3m, factLines[1].GetProperty("volume").GetDecimal());

        var id = Guid.NewGuid();
        object Replace(Guid unit) => new { id, assignment = new { employeeId = employee, date = Day16, workTypeId = world.WorkType, unitId = unit } };
        using var staleUnit = await PostAsync(manager, path + "/replace", seen, Replace(previous.Id));
        Assert.Equal(HttpStatusCode.Conflict, staleUnit.StatusCode);
        var request = Replace(next.Id);
        using var replaced = await PostAsync(manager, path + "/replace", seen, request);
        var result = await ReadAsync(replaced, HttpStatusCode.OK);
        Assert.Equal(id, result.GetProperty("id").GetGuid());
        Assert.Equal(next.Id, result.GetProperty("unitId").GetGuid());

        using var duplicate = await PostAsync(manager, $"{Root}/assignments/{id}/replace", Version(result),
            new { id = Guid.NewGuid(), assignment = new { employeeId = employee, date = Day16, workTypeId = world.WorkType, unitId = next.Id } });
        Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);

        await ChangeUnitAsync(previous);
        using var replayed = await PostAsync(manager, path + "/replace", seen, request);
        var replay = await ReadAsync(replayed, HttpStatusCode.OK);
        Assert.Equal(id, replay.GetProperty("id").GetGuid());
        Assert.Equal(next.Id, replay.GetProperty("unitId").GetGuid());

        var listing = await installer.GetFromJsonAsync<JsonElement>($"{Root}/assignments/mine?date={Day16}");
        var rows = listing.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(2, rows.Length);
        var cancelled = Assert.Single(rows, row => row.GetProperty("cancelled").GetBoolean());
        Assert.Equal(old, cancelled.GetProperty("id").GetGuid());
        Assert.Equal(previous.Id, cancelled.GetProperty("unitId").GetGuid());
        Assert.Equal(id, cancelled.GetProperty("replacedById").GetGuid());
    }

    [Fact]
    public async Task Правка_принятого_отчёта_и_закрытие_компании_сохраняют_историю()
    {
        var world = new ReportWorld(host);
        await world.SeedAsync();
        var (_, installer) = await world.InstallerAsync("Монтажник");
        var (_, reviewer) = await world.ManagerAsync("Принимающий", world.SiteA, WorkModule.NonProjectReview, WorkModule.ReportRead);
        var path = $"{Root}/reports/{Guid.NewGuid()}";
        var line = Guid.NewGuid();
        object Content(decimal hours) => new
        {
            date = Day16, shift = "night", hours, changeId = Guid.NewGuid(),
            lines = new[] { new { id = line, description = "Склад" } },
        };
        using var draft = await PutAsync(installer, path, "0", Content(2));
        using var submitted = await PostAsync(installer, path + "/submit", Version(await ReadAsync(draft, HttpStatusCode.Created)), null);
        using var accepted = await PostAsync(reviewer, path + "/accept", Version(await ReadAsync(submitted, HttpStatusCode.OK)), null);
        var beforeEdit = await ReadAsync(accepted, HttpStatusCode.OK);
        using var unchanged = await PutAsync(installer, path, Version(beforeEdit), Content(2));
        var same = await ReadAsync(unchanged, HttpStatusCode.OK);
        Assert.Empty(same.GetProperty("marks").EnumerateArray());
        Assert.Equal("accepted", same.GetProperty("status").GetString());
        using var edit = await PutAsync(installer, path, Version(same), Content(3));
        var afterEdit = await ReadAsync(edit, HttpStatusCode.OK);
        Assert.Equal("submitted", afterEdit.GetProperty("status").GetString());
        var queue = await reviewer.GetFromJsonAsync<JsonElement>($"{Root}/reports/queue");
        Assert.Equal(1, queue.GetProperty("counts").GetProperty("accepted-changed").GetInt32());
        var row = Assert.Single(queue.GetProperty("items").EnumerateArray());
        var card = await reviewer.GetFromJsonAsync<JsonElement>(path);
        foreach (var item in new[] { row, card, afterEdit })
            Assert.Equal("accepted-changed", Assert.Single(item.GetProperty("marks").EnumerateArray()).GetProperty("code").GetString());
        var summary = await reviewer.GetFromJsonAsync<JsonElement>($"/api/work/summary?from={Day16}&to={Day16}");
        Assert.Empty(summary.GetProperty("employeeHours").EnumerateArray());
        using var acceptedAgain = await PostAsync(reviewer, path + "/accept", Version(afterEdit), null);
        var beforeClosing = await ReadAsync(acceptedAgain, HttpStatusCode.OK);
        Assert.Empty(beforeClosing.GetProperty("marks").EnumerateArray());
        var cleared = await reviewer.GetFromJsonAsync<JsonElement>($"{Root}/reports/queue");
        Assert.Equal(0, cleared.GetProperty("counts").GetProperty("accepted-changed").GetInt32());
        using var closer = await new WorkPeriodWorld(host).CloserAsync();
        await WorkPeriodWorld.CloseAsync(closer, through: Day16, site: world.SiteA);
        using var onSiteClosed = await PutAsync(installer, path, Version(beforeClosing), Content(3));
        var afterSiteClose = await ReadAsync(onSiteClosed, HttpStatusCode.OK);
        var closedPath = $"{Root}/reports/queue?closedPeriod=true";
        Assert.Empty((await reviewer.GetFromJsonAsync<JsonElement>(closedPath)).GetProperty("items").EnumerateArray());
        await WorkPeriodWorld.CloseAsync(closer, through: Day16);
        var closed = await reviewer.GetFromJsonAsync<JsonElement>(closedPath);
        var closedReport = Assert.Single(closed.GetProperty("items").EnumerateArray());
        Assert.Equal(afterSiteClose.GetProperty("id").GetGuid(), closedReport.GetProperty("id").GetGuid());
        Assert.True(closedReport.GetProperty("periodClosed").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await installer.GetAsync(closedPath)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await reviewer.GetAsync($"{Root}/reports/catalog/work-types")).StatusCode);
        using var ordinary = await PutAsync(installer, path, Version(afterSiteClose), Content(4));
        Assert.Equal(HttpStatusCode.Conflict, ordinary.StatusCode);
        var correction = new { reason = "Уточнение часов", report = Content(4) };
        using var forbidden = await PostAsync(installer, path + "/correction", Version(afterSiteClose), correction);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        using var corrected = await PostAsync(reviewer, path + "/correction", Version(afterSiteClose), correction);
        Assert.Equal(2, (await ReadAsync(corrected, HttpStatusCode.OK)).GetProperty("currentVersion").GetInt32());
        var history = await reviewer.GetFromJsonAsync<JsonElement>(path + "/versions");
        Assert.Equal(1, history.GetProperty("atClosingVersion").GetInt32());
        Assert.Equal("Уточнение часов", Assert.Single(history.GetProperty("items").EnumerateArray()).GetProperty("reason").GetString());
        var archived = await installer.GetFromJsonAsync<JsonElement>(path + "/versions/1");
        Assert.Equal(3m, archived.GetProperty("hours").GetDecimal());

        await WorkPeriodWorld.ReopenCompanyAsync(closer, through: Day16);
        Assert.Empty((await reviewer.GetFromJsonAsync<JsonElement>(closedPath)).GetProperty("items").EnumerateArray());
        var correctedList = await reviewer.GetFromJsonAsync<JsonElement>($"{Root}/reports/queue?corrected=true");
        Assert.Equal(closedReport.GetProperty("id").GetGuid(),
            Assert.Single(correctedList.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
        var reopened = await reviewer.GetFromJsonAsync<JsonElement>(path + "?includeVersions=true");
        var current = reopened.GetProperty("report");
        Assert.Equal("accepted", current.GetProperty("status").GetString());
        Assert.False(current.GetProperty("periodClosed").GetBoolean());
        Assert.Equal(2, current.GetProperty("currentVersion").GetInt32());
        Assert.Equal(1, Assert.Single(reopened.GetProperty("history").GetProperty("items").EnumerateArray())
            .GetProperty("number").GetInt32());
    }

    [Fact]
    public async Task Очередь_перелистывается_и_пропускает_закрытый_период()
    {
        var world = new ReportWorld(host);
        await world.SeedAsync();
        var (employee, installer) = await world.InstallerAsync("Монтажник");
        var (_, reviewer) = await world.ManagerAsync("Принимающий", world.SiteA, WorkModule.NonProjectReview);
        using var closer = await new WorkPeriodWorld(host).CloserAsync();
        var closedDay = AssignmentWorld.Day(WorkPeriodWorld.OctoberEnd);
        await WorkPeriodWorld.CloseAsync(closer);
        var oldId = Guid.NewGuid();
        // Запись осталась после закрытия компании при выключенном Work.
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<WorkDbContext>();
            var now = AssignmentHost.Now;
            var old = Report.CreateNonProject(oldId, employee, closedDay, ReportShift.Day, null, null, 0, now, now);
            old.Submit(now, ReportSubmitter.Auto, null, 0, now);
            db.Add(old);
            await db.SaveChangesAsync();
        }

        // Старую запись не показываем, даже когда она единственная.
        var queuePath = $"{Root}/reports/queue?limit=1";
        var empty = await reviewer.GetFromJsonAsync<JsonElement>(queuePath);
        Assert.Empty(empty.GetProperty("items").EnumerateArray());
        var firstId = await SubmitAsync("day");
        var secondId = await SubmitAsync("night");
        var first = await reviewer.GetFromJsonAsync<JsonElement>(queuePath);
        Assert.Equal(firstId, Assert.Single(first.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
        Assert.True(first.GetProperty("more").GetBoolean());
        var second = await reviewer.GetFromJsonAsync<JsonElement>(queuePath + "&offset=1");
        Assert.Equal(secondId, Assert.Single(second.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
        Assert.False(second.GetProperty("more").GetBoolean());
        Assert.Equal(HttpStatusCode.BadRequest, (await reviewer.GetAsync(queuePath + "&offset=-1")).StatusCode);

        async Task<Guid> SubmitAsync(string shift)
        {
            var id = Guid.NewGuid();
            var path = $"{Root}/reports/{id}";
            using var draft = await PutAsync(installer, path, "0", new
            {
                date = Day16, shift, hours = 2m, changeId = Guid.NewGuid(),
                lines = new[] { new { id = Guid.NewGuid(), description = "Склад" } },
            });
            using var pending = await PostAsync(installer, path + "/submit", Version(await ReadAsync(draft, HttpStatusCode.Created)), null);
            pending.EnsureSuccessStatusCode();
            return id;
        }
    }

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, string path, string? seen, object? body) =>
        client.SendAsync(AssignmentWorld.Versioned(HttpMethod.Post, path, seen, body));

    private static string? Version(JsonElement json) => json.GetProperty("version").GetString();

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        Assert.True(response.StatusCode == expected, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return await JsonAsync(response);
    }
}
