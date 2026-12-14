using System.Text.Json;

namespace BHS.CRG.Tests.Integration;

internal sealed partial class WorkIsolationScenario
{
    private const string OutsideRoot = "/api/work/nonproject";
    private const string OutsideAssignments = OutsideRoot + "/assignments";
    private const string OutsideReports = OutsideRoot + "/reports";
    private const string OutsideReport = OutsideReports + "/{id:guid}";
    private readonly Guid outsideTask = Guid.NewGuid();
    private readonly Guid pendingOutside = Guid.NewGuid();
    private string? pendingOutsideVersion;
    private readonly Guid archivedOutside = Guid.NewGuid();

    private Probe[] NonProjectProbes(string date) =>
    [
        new(OutsideAssignments + "/mine", Ok, Closed, Closed, date, Control: ControlReader.Owner,
            NonReportReason: "Только свои задания, без содержимого отчёта."),
        new(OutsideAssignments, Closed, Closed, Closed, date, Control: ControlReader.Manager,
            NonReportReason: "Выдавший видит результат задания без чужих строк и часов."),
        new(OutsideAssignments + "/candidates", Closed, Closed, Closed, date, Control: ControlReader.Manager,
            NonReportReason: "Допустимые сотрудники для выдачи."),
        new(OutsideAssignments + "/catalog/work-types", Closed, Closed, Closed, Control: ControlReader.Manager,
            NonReportReason: "Виды работ для выдачи."),
        new(OutsideReports, Ok, Closed, Closed, Signal: "items[].id, note", Control: ControlReader.Owner),
        new(OutsideReports + "/catalog/work-types", Ok, Closed, Ok, Control: ControlReader.Owner,
            NonReportReason: "Виды работ для ввода своего отчёта и исправления закрытого отчёта принимающим."),
        new(OutsideReports + "/queue", Closed, Closed, Ok, Signal: "items[].id, note"),
        new(OutsideReport, Missing, Closed, Ok, Signal: "id, note"),
        new(OutsideReport + "/assignment-links", Missing, Closed, Ok, $"assignmentId={outsideTask}&version={pendingOutsideVersion}",
            NonReportReason: "Только идентификаторы действующих заданий сотрудника на дату видимого отчёта."),
        new(OutsideReport + "/journal", Missing, Closed, Ok, Signal: "items[].changes[note].after"),
        new(OutsideReport + "/versions", Missing, Closed, Ok, Signal: "items[].number, reason"),
        new(OutsideReport + "/versions/{number:int}", Missing, Closed, Ok, Signal: "id, note"),
    ];

    private async Task SeedOutsideAsync(IsolationReaders readers)
    {
        using var task = await ReportWorld.PutAsync(readers.Manager, $"{OutsideAssignments}/{outsideTask}", "0",
            new { employeeId = employeeB, date = Day, description = "Инвентаризация" });
        task.EnsureSuccessStatusCode();
        var previous = WorkPeriodWorld.OctoberEnd;
        var path = $"{OutsideReports}/{archivedOutside}";
        var old = await SubmitAsync(archivedOutside, previous, null);
        var accepted = await WriteAsync(readers.Executive, path + "/accept", old);
        using var closer = await new WorkPeriodWorld(testHost).CloserAsync();
        await WorkPeriodWorld.CloseAsync(closer, through: previous);
        await WriteAsync(readers.Executive, path + "/correction", accepted,
            new { reason = marker, report = Content(previous, null, 3) });
        pendingOutsideVersion = ReviewWorld.Version(await SubmitAsync(pendingOutside, Day, outsideTask));

        object Content(string date, Guid? taskId, int hours) => new
        {
            date, shift = "day", hours, note = marker, changeId = Guid.NewGuid(),
            lines = new[] { new { id = Guid.NewGuid(), description = "Инвентаризация", dailyAssignmentId = taskId } },
        };

        async Task<JsonElement> SubmitAsync(Guid id, string date, Guid? taskId)
        {
            var url = $"{OutsideReports}/{id}";
            using var draft = await ReportWorld.PutAsync(readers.Owner, url, "0", Content(date, taskId, 2));
            draft.EnsureSuccessStatusCode();
            return await WriteAsync(readers.Owner, url + "/submit", await ReportWorld.JsonAsync(draft));
        }

        static async Task<JsonElement> WriteAsync(HttpClient client, string path, JsonElement seen, object? body = null)
        {
            using var request = AssignmentWorld.Versioned(HttpMethod.Post, path, ReviewWorld.Version(seen), body);
            using var response = await client.SendAsync(request);
            response.EnsureSuccessStatusCode();
            return await ReportWorld.JsonAsync(response);
        }
    }

    private void CheckOutsidePayload(JsonElement body, string template, bool positive)
    {
        switch (template)
        {
            case OutsideAssignments + "/mine" when !positive:
            case OutsideReports when !positive:
                Assert.Empty(Items(body));
                break;
            case OutsideAssignments + "/mine":
            case OutsideAssignments:
                var task = Assert.Single(Items(body));
                Assert.Equal(outsideTask, task.GetProperty("id").GetGuid());
                Assert.Equal(0, task.GetProperty("acceptedFacts").GetInt32());
                Assert.False(task.TryGetProperty("hours", out _));
                Assert.False(task.TryGetProperty("lines", out _));
                break;
            case OutsideAssignments + "/candidates":
                Assert.Contains(Items(body), row => row.GetProperty("employeeId").GetGuid() == employeeB);
                break;
            case OutsideAssignments + "/catalog/work-types":
            case OutsideReports + "/catalog/work-types":
                Assert.Contains(Items(body), row => row.GetProperty("id").GetGuid() == world.WorkType);
                break;
            case OutsideReports:
                Assert.Equal(new[] { archivedOutside, pendingOutside }.Order(),
                    Items(body).Select(row => row.GetProperty("id").GetGuid()).Order());
                Assert.All(Items(body), row => Assert.Equal(marker, row.GetProperty("note").GetString()));
                break;
            case OutsideReports + "/queue":
            case OutsideReport:
            case OutsideReport + "/versions/{number:int}":
                var report = template == OutsideReports + "/queue" ? Assert.Single(Items(body)) : body;
                Assert.Equal(template.EndsWith("{number:int}", StringComparison.Ordinal) ? archivedOutside : pendingOutside,
                    report.GetProperty("id").GetGuid());
                Assert.Equal(marker, report.GetProperty("note").GetString());
                Assert.Equal(2m, report.GetProperty("hours").GetDecimal());
                break;
            case OutsideReport + "/assignment-links":
                Assert.Equal(outsideTask, Assert.Single(Items(body)).GetGuid());
                break;
            case OutsideReport + "/journal":
                AssertJournalNote(body, marker);
                break;
            case OutsideReport + "/versions":
                var version = Assert.Single(Items(body));
                Assert.Equal(1, version.GetProperty("number").GetInt32());
                Assert.Equal(marker, version.GetProperty("reason").GetString());
                break;
            default:
                throw new InvalidOperationException(template);
        }
    }
}
