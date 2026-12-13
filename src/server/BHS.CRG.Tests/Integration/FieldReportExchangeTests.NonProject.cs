using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Modules.Work;
using BHS.CRG.Modules.Work.Data;
using static BHS.CRG.Tests.Integration.FieldReportClient;
using static BHS.CRG.Tests.Integration.ReportWorld;
using static BHS.CRG.Tests.Integration.ReviewWorld;

namespace BHS.CRG.Tests.Integration;

public sealed partial class FieldReportExchangeTests
{
    [Fact]
    public async Task NonProject_offline_proof_survives_cancellation_and_does_not_enter_the_old_feed()
    {
        await World.SeedAsync();
        var (_, manager) = await World.ManagerAsync("Менеджер", World.SiteA,
            WorkModule.DevicesManage, WorkModule.NonProjectAssign, WorkModule.NonProjectReview, WorkModule.SitesAll);
        var employee = await World.EmployeeAsync("Монтажник");
        await World.Assignments.AssignedAsync(employee, World.SiteA, AssignmentKind.Installer, Day16, Day16);
        using var phone = host.CreateClient();
        await ConnectAsync(manager, phone, employee);

        var info = await phone.GetFromJsonAsync<JsonElement>("/api/field/info");
        Assert.True(info.GetProperty("nonProjectReports").GetBoolean());
        var assignmentId = Guid.NewGuid();
        var description = new string('Ж', 1200);
        var assignmentPath = $"/api/work/nonproject/assignments/{assignmentId}";
        using var issued = await PutAsync(manager, assignmentPath, "0",
            new { employeeId = employee, date = Day16, description });
        var assignment = await ReadAsync(issued, HttpStatusCode.OK);
        var selection = await phone.GetFromJsonAsync<JsonElement>($"/api/field/v1/nonproject/assignments?date={Day16}");
        var row = Assert.Single(selection.GetProperty("items").EnumerateArray());
        var proof = row.GetProperty("assignmentProof").GetString();
        Assert.False(string.IsNullOrEmpty(proof));
        Assert.True(proof.Length <= 8192);

        using var cancelled = await SendAsync(manager, HttpMethod.Post, $"{assignmentPath}/cancel", Version(assignment), null);
        cancelled.EnsureSuccessStatusCode();
        var refreshed = await phone.GetFromJsonAsync<JsonElement>($"/api/field/v1/nonproject/assignments?date={Day16}");
        var closed = Assert.Single(refreshed.GetProperty("items").EnumerateArray());
        Assert.False(closed.GetProperty("canTransfer").GetBoolean());
        Assert.Equal(JsonValueKind.Null, closed.GetProperty("assignmentProof").ValueKind);

        var id = Guid.NewGuid();
        var line = Guid.NewGuid();
        var change = Guid.NewGuid();
        var path = $"/api/field/v1/nonproject/reports/{id}";
        object Draft(string? token) => new
        {
            date = Day16, shift = "night", hours = 2m, changeId = change,
            lines = new[] { new { id = line, description, dailyAssignmentId = assignmentId, assignmentProof = token } },
        };
        await RefusedAsync(SendAsync(phone, HttpMethod.Put, path, null, Draft(proof)), HttpStatusCode.BadRequest, "invalid-request");
        await RefusedAsync(SendAsync(phone, HttpMethod.Put, path, "0", Draft(null)), HttpStatusCode.BadRequest, "assignment-link-invalid");
        using var saved = await SendAsync(phone, HttpMethod.Put, path, "0", Draft(proof));
        var report = await ReadAsync(saved, HttpStatusCode.Created);
        Assert.True(Assert.Single(report.GetProperty("lines").EnumerateArray()).GetProperty("assignmentCancelled").GetBoolean());
        using var replayed = await SendAsync(phone, HttpMethod.Put, path, "0", Draft(proof));
        Assert.True((await ReadAsync(replayed, HttpStatusCode.OK)).GetProperty("replayed").GetBoolean());

        var outside = await phone.GetFromJsonAsync<JsonElement>("/api/field/v1/nonproject/reports");
        Assert.Equal(id, Assert.Single(outside.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
        var old = await phone.GetFromJsonAsync<JsonElement>("/api/field/v1/reports");
        Assert.Empty(old.GetProperty("items").EnumerateArray());

        var submitBody = new { changeId = Guid.NewGuid() };
        using var submitted = await SendAsync(phone, HttpMethod.Post, path + "/submit", Version(report), submitBody);
        var pending = await ReadAsync(submitted, HttpStatusCode.OK);
        using var duplicate = await SendAsync(phone, HttpMethod.Post, path + "/submit", Version(pending),
            new { changeId = Guid.NewGuid() });
        var already = await ReadAsync(duplicate, HttpStatusCode.OK);
        Assert.Equal(Version(pending), Version(already));
        Assert.True(already.GetProperty("replayed").GetBoolean());
        await RefusedAsync(SendAsync(phone, HttpMethod.Post, path + "/submit", Version(report), new { changeId = Guid.NewGuid() }),
            HttpStatusCode.Conflict, "version-conflict");
        var officePath = $"/api/work/nonproject/reports/{id}/accept";
        using var accepted = await SendAsync(manager, HttpMethod.Post, officePath, Version(pending), null);
        accepted.EnsureSuccessStatusCode();
        using var closer = await new WorkPeriodWorld(host).CloserAsync();
        await WorkPeriodWorld.CloseAsync(closer, through: Day16);

        using var submitReplay = await SendAsync(phone, HttpMethod.Post, path + "/submit", Version(report), submitBody);
        var receipt = await ReadAsync(submitReplay, HttpStatusCode.OK);
        Assert.True(receipt.GetProperty("replayed").GetBoolean());
        Assert.Equal("accepted", receipt.GetProperty("status").GetString());
        using var saveReplay = await SendAsync(phone, HttpMethod.Put, path, "0", Draft(proof));
        var latest = await ReadAsync(saveReplay, HttpStatusCode.OK);
        Assert.True(latest.GetProperty("replayed").GetBoolean());
        Assert.Equal(Version(report), latest.GetProperty("appliedVersion").GetString());
        Assert.Equal(Version(pending), receipt.GetProperty("appliedVersion").GetString());
        Assert.Equal(Version(receipt), Version(latest));
        Assert.NotEqual(Version(report), Version(latest));
        await RefusedAsync(SendAsync(phone, HttpMethod.Post, path + "/submit", Version(receipt), new { changeId = Guid.NewGuid() }),
            HttpStatusCode.Conflict, "period-closed");
    }
}
