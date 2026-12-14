using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Modules.Work;
using static BHS.CRG.Tests.Integration.ReportWorld;

namespace BHS.CRG.Tests.Integration;

public sealed partial class NonProjectReportTests
{

    [Fact]
    public async Task Проверка_связи_после_переноса_черновика_отклоняет_прежнюю_версию_а_факт_остаётся_на_исходной_дате()
    {
        const string nextDay = "2026-11-17";
        var world = new ReportWorld(host);
        await world.SeedAsync();
        var (_, manager) = await world.Assignments.UserAsync("Выдающий", WorkModule.NonProjectAssign);
        var (employee, installer) = await world.InstallerAsync("Исполнитель");
        var taskId = Guid.NewGuid();
        using var issued = await PutAsync(manager, $"{Root}/assignments/{taskId}", "0",
            new { employeeId = employee, date = Day16, workTypeId = world.WorkType });
        issued.EnsureSuccessStatusCode();

        var path = $"{Root}/reports/{Guid.NewGuid()}";
        var sourceId = Guid.NewGuid();
        object Content(string date, decimal hours) => new
        {
            date, shift = "day", hours, changeId = Guid.NewGuid(),
            lines = new[] { new { id = sourceId, description = "Склад" } },
        };
        using var created = await PutAsync(installer, path, "0", Content(Day16, 2));
        var original = await ReadAsync(created, HttpStatusCode.Created);
        using var revised = await PutAsync(installer, path, Version(original), Content(Day16, 3));
        revised.EnsureSuccessStatusCode();
        var seen = await installer.GetFromJsonAsync<JsonElement>(path);
        string Lookup(JsonElement snapshot) => $"{path}/assignment-links?assignmentId={taskId}&version={Version(snapshot)}";
        var candidates = await installer.GetFromJsonAsync<JsonElement>(Lookup(seen));
        Assert.Equal(taskId, Assert.Single(candidates.GetProperty("items").EnumerateArray()).GetGuid());

        using var transfer = await PutAsync(installer, path, Version(seen), Content(nextDay, 3));
        var moved = await ReadAsync(transfer, HttpStatusCode.OK);
        using var oldLookup = await installer.GetAsync(Lookup(seen));
        var conflict = await ReadAsync(oldLookup, HttpStatusCode.Conflict);
        Assert.Equal("version-conflict", conflict.GetProperty("code").GetString());
        var atNewDate = await installer.GetFromJsonAsync<JsonElement>(Lookup(moved));
        Assert.Empty(atNewDate.GetProperty("items").EnumerateArray());

        using var savedAtOriginalDate = await PutAsync(installer, $"{Root}/reports/{Guid.NewGuid()}", "0",
            new
            {
                date = Day16, shift = "day", hours = 4m, changeId = Guid.NewGuid(),
                lines = new[] { new { id = Guid.NewGuid(), workTypeId = world.WorkType,
                    unitId = world.Unit, volume = 5m, dailyAssignmentId = taskId } },
            });
        var kept = await ReadAsync(savedAtOriginalDate, HttpStatusCode.Created);
        var fact = Assert.Single(kept.GetProperty("lines").EnumerateArray());
        Assert.Equal(taskId, fact.GetProperty("dailyAssignmentId").GetGuid());
        Assert.Equal(world.Unit, fact.GetProperty("unitId").GetGuid());
        Assert.Equal(5m, fact.GetProperty("volume").GetDecimal());
        var after = await installer.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal(nextDay, after.GetProperty("date").GetString());
        Assert.Equal(Version(moved), Version(after));
    }

    [Fact]
    public async Task Сверка_восстанавливает_действующее_задание_и_учитывает_его_позднюю_отмену()
    {
        var world = new ReportWorld(host);
        await world.SeedAsync();
        var (_, manager) = await world.Assignments.UserAsync("Выдающий", WorkModule.NonProjectAssign);
        var (_, reviewer) = await world.Assignments.UserAsync("Принимающий", WorkModule.NonProjectReview);
        var (_, observer) = await world.Assignments.UserAsync("Чтение отчётов", WorkModule.ReportRead);
        var (employee, installer) = await world.InstallerAsync("Исполнитель");
        var otherEmployee = await world.EmployeeAsync("Другой исполнитель");
        var (otherUser, otherInstaller) = await world.Assignments.UserAsync("Другой исполнитель", WorkModule.ReportOwn, WorkModule.ReportRead);
        await world.Assignments.LinkAsync(otherEmployee, otherUser);
        var active = await IssueAsync(employee, Day16);
        var otherDay = await IssueAsync(employee, "2026-11-17");
        var otherPerson = await IssueAsync(otherEmployee, Day16);
        var activeId = active.GetProperty("id").GetGuid();
        var lineId = Guid.NewGuid();
        var path = $"{Root}/reports/{Guid.NewGuid()}";
        var ids = string.Join('&', new[] { active, otherDay, otherPerson }.Select(x => "assignmentId=" + x.GetProperty("id").GetGuid()));
        string Lookup(JsonElement snapshot) => $"{path}/assignment-links?{ids}&version={Version(snapshot)}";

        object Content(bool linked) => new
        {
            date = Day16, shift = "day", hours = 2m, changeId = Guid.NewGuid(),
            lines = linked ? new[] { new { id = lineId, description = "Склад", dailyAssignmentId = activeId } } : [],
        };

        using var created = await PutAsync(installer, path, "0", Content(true));
        var draft = await ReadAsync(created, HttpStatusCode.Created);
        using var hiddenDraft = await reviewer.GetAsync(Lookup(draft));
        Assert.Equal(HttpStatusCode.NotFound, hiddenDraft.StatusCode);
        using var submitted = await PostAsync(installer, path + "/submit", Version(draft), null);
        using var accepted = await PostAsync(reviewer, path + "/accept", Version(await ReadAsync(submitted, HttpStatusCode.OK)), null);
        var report = await ReadAsync(accepted, HttpStatusCode.OK);
        using var closer = await new WorkPeriodWorld(host).CloserAsync();
        await WorkPeriodWorld.CloseAsync(closer, through: Day16);

        var removed = await CorrectAsync(report, false);
        foreach (var allowed in new[] { reviewer, installer })
        {
            var candidates = await allowed.GetFromJsonAsync<JsonElement>(Lookup(removed));
            Assert.Equal(activeId, Assert.Single(candidates.GetProperty("items").EnumerateArray()).GetGuid());
        }
        foreach (var denied in new[] { manager, observer })
        {
            using var response = await denied.GetAsync(Lookup(removed));
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }
        using var foreign = await otherInstaller.GetAsync(Lookup(removed));
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        var restored = await CorrectAsync(removed, true);
        Assert.Equal(activeId, Assert.Single(restored.GetProperty("lines").EnumerateArray()).GetProperty("dailyAssignmentId").GetGuid());
        var listing = await manager.GetFromJsonAsync<JsonElement>($"{Root}/assignments?date={Day16}");
        var result = Assert.Single(listing.GetProperty("items").EnumerateArray(), x => x.GetProperty("id").GetGuid() == activeId);
        Assert.Equal(1, result.GetProperty("acceptedFacts").GetInt32());

        var removedAgain = await CorrectAsync(restored, false);
        using var cancelled = await PostAsync(manager, $"{Root}/assignments/{activeId}/cancel", Version(active), null);
        await ReadAsync(cancelled, HttpStatusCode.OK);
        var afterCancel = await reviewer.GetFromJsonAsync<JsonElement>(Lookup(removedAgain));
        Assert.Empty(afterCancel.GetProperty("items").EnumerateArray());
        using var stale = await PostAsync(reviewer, path + "/correction", Version(removedAgain),
            new { reason = "Вернули работу", report = Content(true) });
        var refusal = await ReadAsync(stale, HttpStatusCode.BadRequest);
        Assert.Equal("assignment-cancelled", refusal.GetProperty("code").GetString());

        async Task<JsonElement> IssueAsync(Guid who, string day)
        {
            using var issued = await PutAsync(manager, $"{Root}/assignments/{Guid.NewGuid()}", "0",
                new { employeeId = who, date = day, description = "Склад" });
            return await ReadAsync(issued, HttpStatusCode.OK);
        }

        async Task<JsonElement> CorrectAsync(JsonElement previous, bool linked)
        {
            using var corrected = await PostAsync(reviewer, path + "/correction", Version(previous),
                new { reason = "Уточнение состава", report = Content(linked) });
            return await ReadAsync(corrected, HttpStatusCode.OK);
        }
    }
}
