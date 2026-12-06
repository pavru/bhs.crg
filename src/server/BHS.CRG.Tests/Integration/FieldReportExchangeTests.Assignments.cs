using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Modules.Work;
using BHS.CRG.Modules.Work.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static BHS.CRG.Tests.Integration.FieldReportClient;
using static BHS.CRG.Tests.Integration.ReportWorld;
using static BHS.CRG.Tests.Integration.ReviewWorld;

namespace BHS.CRG.Tests.Integration;

public sealed partial class FieldReportExchangeTests
{
    private const string AssignmentRead = "/api/field/v1/daily-assignments";
    private const string AssignmentReports = "/api/field/v1/assignment-reports";

    [Fact]
    public async Task Mobile_assignments_use_site_local_today_and_refuse_revoked_reads()
    {
        await World.SeedAsync();
        using var office = await ManagerAsync();
        using var phone = host.CreateClient();
        var moscow = await World.Assignments.SiteAsync("Москва", "Europe/Moscow");
        var east = await World.Assignments.SiteAsync("Дальний Восток", "Asia/Vladivostok");
        var employee = await World.EmployeeAsync("Монтажник без учётной записи");
        await World.Assignments.AssignedAsync(employee, moscow, AssignmentKind.Installer, "2026-10-25", "2026-11-02");
        var assignment = await World.Assignments.AssignedAsync(employee, east, AssignmentKind.Installer, "2026-10-25", "2026-11-02");
        var credentials = await ConnectAsync(office, phone, employee);
        var today = await phone.GetFromJsonAsync<JsonElement>(AssignmentRead);
        var groups = today.GetProperty("items").EnumerateArray().ToDictionary(row => row.GetProperty("constructionId").GetGuid());
        Assert.Equal("2026-10-31", groups[moscow].GetProperty("date").GetString());
        Assert.Equal("2026-11-01", groups[east].GetProperty("date").GetString());
        Assert.All(groups.Values, group => Assert.Empty(group.GetProperty("items").EnumerateArray()));
        var selected = await phone.GetFromJsonAsync<JsonElement>($"{AssignmentRead}?date=2026-11-02");
        Assert.All(selected.GetProperty("items").EnumerateArray(),
            group => Assert.Equal("2026-11-02", group.GetProperty("date").GetString()));
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<WorkDbContext>();
            db.Remove(await db.Assignments.SingleAsync(row => row.Id == assignment));
            await db.SaveChangesAsync();
        }
        var changed = await phone.GetFromJsonAsync<JsonElement>(AssignmentRead);
        Assert.Equal(moscow, Assert.Single(changed.GetProperty("items").EnumerateArray()).GetProperty("constructionId").GetGuid());
        await RevokeAsync(office, credentials, "replacement");
        await RefusedAsync(phone.GetAsync(AssignmentRead), HttpStatusCode.Forbidden, "device-revoked");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Mobile_assignment_proof_survives_removal_and_replays_with_the_same_link(bool create)
    {
        await World.SeedAsync();
        var (_, manager) = await World.ManagerAsync("Менеджер", World.SiteA,
            WorkModule.DevicesManage, WorkModule.Assign, WorkModule.SitesAll);
        using var office = manager;
        using var phone = host.CreateClient();
        using var otherPhone = host.CreateClient();
        var employee = await World.EmployeeAsync("Один человек");
        var other = await World.EmployeeAsync("Один человек");
        await World.Assignments.AssignedAsync(employee, World.SiteA, AssignmentKind.Installer, "2026-10-01", "2026-11-30");
        await World.Assignments.AssignedAsync(other, World.SiteA, AssignmentKind.Installer, "2026-10-01", "2026-11-30");
        var rowId = Guid.NewGuid();
        var otherRowId = Guid.NewGuid();
        var assignmentRoot = $"/api/work/daily-assignments/sites/{World.SiteA}";
        foreach (var (worker, row) in new[] { (employee, rowId), (other, otherRowId) })
        {
            using var made = await PutAsync(office, $"{assignmentRoot}/employees/{worker}/dates/{Day16}/manual/{row}",
                "0", new { workTypeId = World.WorkType, plannedVolume = 80m });
            made.EnsureSuccessStatusCode();
        }
        var credentials = await ConnectAsync(office, phone, employee);
        await ConnectAsync(office, otherPhone, other);
        using var rejectedOffice = await office.GetAsync($"{AssignmentRead}?date={Day16}");
        Assert.Equal(HttpStatusCode.Unauthorized, rejectedOffice.StatusCode);
        await RefusedAsync(phone.GetAsync($"{AssignmentRead}?date={Day16}&employeeId={other}"),
            HttpStatusCode.BadRequest, "invalid-request");
        var items = await phone.GetFromJsonAsync<JsonElement>($"{AssignmentRead}?date={Day16}");
        var site = Assert.Single(items.GetProperty("items").EnumerateArray());
        var assigned = Assert.Single(site.GetProperty("items").EnumerateArray());
        Assert.Equal(rowId, assigned.GetProperty("dailyAssignmentId").GetGuid());
        Assert.Equal(80m, assigned.GetProperty("plannedVolume").GetDecimal());
        Assert.True(assigned.GetProperty("canTransfer").GetBoolean());
        var proof = assigned.GetProperty("assignmentProof").GetString()!;
        await RotateAsync(phone, credentials);
        using var beforeRemoval = await office.GetAsync($"{assignmentRoot}?date={Day16}");
        var own = Assert.Single((await JsonAsync(beforeRemoval)).GetProperty("employees").EnumerateArray(),
            item => item.GetProperty("employeeId").GetGuid() == employee);
        var version = Version(own.GetProperty("items")[0]);
        using var removed = await PutAsync(office, $"{assignmentRoot}/manual/{rowId}", version, new { excluded = true });
        removed.EnsureSuccessStatusCode();
        var snapshot = await phone.GetFromJsonAsync<JsonElement>($"{AssignmentRead}?date={Day16}");
        Assert.Empty(snapshot.GetProperty("items")[0].GetProperty("items").EnumerateArray());

        var id = Guid.NewGuid();
        var line = Guid.NewGuid();
        var change = Guid.NewGuid();
        object Write(string? assignmentProof, string date = Day16) => new
        {
            id, constructionId = World.SiteA, date, shift = "day", hours = 8, changeId = change,
            lines = new[] { new { id = line, workTypeId = World.WorkType, unitId = World.Unit,
                volume = 65m, dailyAssignmentId = rowId, assignmentProof } },
        };
        var field = new FieldReportClient(phone);
        var path = create ? AssignmentReports : $"{AssignmentReports}/{id}";
        var verb = create ? HttpMethod.Post : HttpMethod.Put;
        var seen = default(string?);
        if (!create)
        {
            using var ordinary = await field.CreateAsync(World.Draft(id, World.SiteA, line: false, changeId: Guid.NewGuid()));
            seen = Version(await ReadAsync(ordinary, HttpStatusCode.Created));
            await RefusedAsync(SendAsync(phone, verb, path, null, Write(proof)), HttpStatusCode.BadRequest, "invalid-request");
            await RefusedAsync(SendAsync(phone, verb, path, "4294967294", Write(proof)), HttpStatusCode.Conflict, "version-conflict");
        }
        else
        {
            await RefusedAsync(SendAsync(otherPhone, verb, path, null, Write(proof)),
                HttpStatusCode.BadRequest, "assignment-link-invalid");
            await RefusedAsync(SendAsync(phone, verb, path, null, Write(proof, "2026-11-17")),
                HttpStatusCode.BadRequest, "assignment-link-invalid");
        }
        await RefusedAsync(SendAsync(phone, verb, path, seen, Write(null)), HttpStatusCode.BadRequest, "assignment-link-invalid");
        await RefusedAsync(SendAsync(phone, verb, create ? FieldReportClient.Path : $"{FieldReportClient.Path}/{id}", seen, Write(proof)),
            HttpStatusCode.BadRequest, "assignment-link-invalid");
        using var saved = await SendAsync(phone, verb, path, seen, Write(proof));
        var report = await ReadAsync(saved, create ? HttpStatusCode.Created : HttpStatusCode.OK);
        Assert.Equal(rowId, ReadLink(report));
        using var retry = await SendAsync(phone, verb, path, seen, Write(proof));
        var replay = await ReadAsync(retry, HttpStatusCode.OK);
        Assert.True(replay.GetProperty("replayed").GetBoolean());
        Assert.Equal(rowId, ReadLink(replay));
        using var legacy = await field.ChangeAsync(id, Version(replay),
            World.Draft(id, World.SiteA, lineId: line, volume: 64m, changeId: Guid.NewGuid()));
        Assert.Equal(rowId, ReadLink(await ReadAsync(legacy, HttpStatusCode.OK)));
        using var read = await field.GetAsync(id);
        Assert.Equal(rowId, ReadLink(await ReadAsync(read, HttpStatusCode.OK)));
        Assert.Equal(rowId, ReadLink((await field.FeedAsync()).GetProperty("items")[0]));
    }

    private static Guid ReadLink(JsonElement report)
    {
        var item = Assert.Single(report.GetProperty("lines").EnumerateArray());
        Assert.False(item.TryGetProperty("assignmentProof", out _));
        return item.GetProperty("assignment").GetProperty("dailyAssignmentId").GetGuid();
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string path,
        string? version, object body)
    {
        using var request = AssignmentWorld.Versioned(method, path, version, body);
        request.Headers.Add("X-Field-Version-Code", WorkModule.MinimumFieldSenderVersionCode.ToString(
            System.Globalization.CultureInfo.InvariantCulture));
        return await client.SendAsync(request);
    }
}
