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

    [Fact]
    public async Task Extra_assignment_is_delivered_after_cancellation_with_its_original_proof()
    {
        await World.SeedAsync();
        var (_, office) = await World.ManagerAsync("Менеджер", World.SiteA,
            WorkModule.DevicesManage, WorkModule.Assign, WorkModule.SitesAll);
        using var phone = host.CreateClient();
        var employee = await World.EmployeeAsync("Разовая работа");
        var credentials = await ConnectAsync(office, phone, employee);
        using var anotherPhone = host.CreateClient();
        var another = await World.EmployeeAsync("Другой монтажник");
        await ConnectAsync(office, anotherPhone, another);
        var root = $"/api/work/daily-assignments/extra-sites/{World.SiteA}";
        var row = Guid.NewGuid();
        using var created = await PutAsync(office, $"{root}/employees/{employee}/dates/{Day16}/manual/{row}",
            "0", new { workTypeId = World.WorkType });
        created.EnsureSuccessStatusCode();
        var saved = await JsonAsync(created);

        var legacy = await phone.GetFromJsonAsync<JsonElement>($"{AssignmentRead}?date={Day16}");
        Assert.Empty(legacy.GetProperty("items").EnumerateArray());
        var path = $"{AssignmentRead}?date={Day16}&extraSiteAssignments=true";
        var current = await phone.GetFromJsonAsync<JsonElement>(path);
        var site = Assert.Single(current.GetProperty("items").EnumerateArray());
        Assert.True(site.GetProperty("restricted").GetBoolean());
        Assert.Equal(World.SiteA, site.GetProperty("constructionId").GetGuid());
        var work = Assert.Single(site.GetProperty("items").EnumerateArray());
        Assert.True(work.GetProperty("isExtra").GetBoolean());
        var proof = work.GetProperty("assignmentProof").GetString();
        Assert.False(string.IsNullOrEmpty(proof));

        using var cancelled = await PutAsync(office, $"{root}/manual/{row}", Version(saved), new { excluded = true });
        cancelled.EnsureSuccessStatusCode();
        var snapshot = await phone.GetFromJsonAsync<JsonElement>(path);
        Assert.Empty(snapshot.GetProperty("items").EnumerateArray());

        var id = Guid.NewGuid();
        var extra = $"{AssignmentReports}/extra";
        var payload = new
        {
            id, constructionId = World.SiteA, date = Day16, shift = "day", hours = 8, changeId = Guid.NewGuid(),
            lines = new[] { new { id = Guid.NewGuid(), workTypeId = World.WorkType, unitId = World.Unit,
                volume = 65m, dailyAssignmentId = row, assignmentProof = proof } },
        };
        await RefusedAsync(SendAsync(phone, HttpMethod.Post, extra, null, payload),
            HttpStatusCode.BadRequest, "invalid-request");
        await RefusedAsync(SendAsync(phone, HttpMethod.Post, extra, "100", payload),
            HttpStatusCode.Conflict, "version-conflict");
        await RefusedAsync(SendAsync(anotherPhone, HttpMethod.Post, extra, "0", payload),
            HttpStatusCode.BadRequest, "assignment-link-invalid");
        using var write = await SendAsync(phone, HttpMethod.Post, extra, "0", payload);
        var report = await ReadAsync(write, HttpStatusCode.Created);
        Assert.Equal(row, ReadLink(report));
        using var retry = await SendAsync(phone, HttpMethod.Post, extra, "0", payload);
        Assert.True((await ReadAsync(retry, HttpStatusCode.OK)).GetProperty("replayed").GetBoolean());
        Assert.Equal(1, await World.ReportCountAsync());
        var field = new FieldReportClient(phone);
        using var submission = await field.SubmitAsync(id, Version(report), Guid.NewGuid(), Evening16);
        _ = await ReadAsync(submission, HttpStatusCode.OK);
        var reviewed = await AsManagerAsync(office, id);
        Assert.Contains(reviewed.GetProperty("marks").EnumerateArray(), mark =>
            mark.GetProperty("code").GetString() == "assignment-cancelled");
        await RevokeAsync(office, credentials, "replacement");
        await RefusedAsync(SendAsync(phone, HttpMethod.Post, extra, "0",
            payload with { id = Guid.NewGuid(), shift = "night", changeId = Guid.NewGuid() }),
            HttpStatusCode.Forbidden, "device-revoked");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Field_can_replace_an_existing_extra_assignment_after_submission(bool accepted)
    {
        await World.SeedAsync();
        var (_, office) = await World.ManagerAsync("Менеджер", World.SiteA,
            WorkModule.DevicesManage, WorkModule.Assign, WorkModule.SitesAll);
        using var phone = host.CreateClient();
        var employee = await World.EmployeeAsync("Разовая работа");
        await ConnectAsync(office, phone, employee);
        var root = $"/api/work/daily-assignments/extra-sites/{World.SiteA}";
        var rows = new[] { Guid.NewGuid(), Guid.NewGuid() };
        foreach (var row in rows)
        {
            using var issued = await PutAsync(office, $"{root}/employees/{employee}/dates/{Day16}/manual/{row}",
                "0", new { workTypeId = World.WorkType });
            issued.EnsureSuccessStatusCode();
        }

        var snapshot = await phone.GetFromJsonAsync<JsonElement>($"{AssignmentRead}?date={Day16}&extraSiteAssignments=true");
        var proofs = Assert.Single(snapshot.GetProperty("items").EnumerateArray()).GetProperty("items").EnumerateArray()
            .ToDictionary(item => item.GetProperty("dailyAssignmentId").GetGuid(),
                item => item.GetProperty("assignmentProof").GetString());
        var (id, lineId) = (Guid.NewGuid(), Guid.NewGuid());
        var extra = $"{AssignmentReports}/extra";
        var line = new { id = lineId, workTypeId = World.WorkType, unitId = World.Unit, volume = 65m,
            dailyAssignmentId = rows[0], assignmentProof = proofs[rows[0]] };
        var body = new { id, constructionId = World.SiteA, date = Day16, shift = "day", hours = 8,
            changeId = Guid.NewGuid(), lines = new[] { line } };
        using var create = await SendAsync(phone, HttpMethod.Post, extra, "0", body);
        var draft = await ReadAsync(create, HttpStatusCode.Created);
        Assert.Equal(rows[0], ReadLink(draft));
        var field = new FieldReportClient(phone);
        using var submit = await field.SubmitAsync(id, Version(draft), Guid.NewGuid(), Evening16);
        var previous = await ReadAsync(submit, HttpStatusCode.OK);
        if (accepted)
        {
            using var accept = await AcceptAsync(office, id, Version(previous));
            previous = await ReadAsync(accept, HttpStatusCode.OK);
        }

        var replacement = line with { dailyAssignmentId = rows[1], assignmentProof = proofs[rows[1]], volume = 70m };
        await RefusedAsync(SendAsync(phone, HttpMethod.Put, $"{extra}/{id}", Version(previous),
            body with { changeId = Guid.NewGuid(), lines = [line, replacement with { id = Guid.NewGuid() }] }),
            HttpStatusCode.Conflict, "report-status");
        var edit = body with { changeId = Guid.NewGuid(), lines = [replacement] };
        using var changed = await SendAsync(phone, HttpMethod.Put, $"{extra}/{id}", Version(previous), edit);
        var current = await ReadAsync(changed, HttpStatusCode.OK);
        Assert.Equal(rows[1], ReadLink(current));
        Assert.Equal("submitted", current.GetProperty("status").GetString());
        Assert.Equal(id, current.GetProperty("id").GetGuid());
        Assert.Equal(lineId, current.GetProperty("lines")[0].GetProperty("id").GetGuid());
        Assert.Equal(70m, current.GetProperty("lines")[0].GetProperty("volume").GetDecimal());
    }

    [Fact]
    public async Task Extra_assignment_does_not_change_legacy_first_delivery_after_regular_assignment_ends()
    {
        await World.SeedAsync();
        var (_, office) = await World.ManagerAsync("Менеджер", World.SiteA,
            WorkModule.DevicesManage, WorkModule.Assign, WorkModule.SitesAll);
        using var phone = host.CreateClient();
        var employee = await World.EmployeeAsync("Обычная работа");
        var placement = await World.Assignments.AssignedAsync(employee, World.SiteA, AssignmentKind.Installer, Day16, Day16);
        await ConnectAsync(office, phone, employee);
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<WorkDbContext>();
            db.Remove(await db.Assignments.SingleAsync(row => row.Id == placement));
            await db.SaveChangesAsync();
        }
        var root = $"/api/work/daily-assignments/extra-sites/{World.SiteA}";
        using var extra = await PutAsync(office, $"{root}/employees/{employee}/dates/{Day16}/manual/{Guid.NewGuid()}",
            "0", new { workTypeId = World.WorkTypeNeedsPlace });
        extra.EnsureSuccessStatusCode();

        var id = Guid.NewGuid();
        var operation = World.Draft(id, World.SiteA, changeId: Guid.NewGuid());
        var field = new FieldReportClient(phone);
        using var write = await field.CreateAsync(operation);
        var report = await ReadAsync(write, HttpStatusCode.Created);
        Assert.False(report.GetProperty("assignedOnDate").GetBoolean());
        Assert.False(report.GetProperty("hasExtraAssignmentScope").GetBoolean());
        using var replay = await field.CreateAsync(operation);
        Assert.True((await ReadAsync(replay, HttpStatusCode.OK)).GetProperty("replayed").GetBoolean());
        using var submission = await field.SubmitAsync(id, Version(report), Guid.NewGuid(), Evening16);
        _ = await ReadAsync(submission, HttpStatusCode.OK);
        var reviewed = await AsManagerAsync(office, id);
        Assert.Contains(reviewed.GetProperty("marks").EnumerateArray(), mark =>
            mark.GetProperty("code").GetString() == "site-not-assigned");
        Assert.Equal(1, await World.ReportCountAsync());
    }

    [Fact]
    public async Task Extra_snapshot_racing_with_cancellation_issues_only_a_deliverable_proof_or_no_row()
    {
        await World.SeedAsync();
        var (_, office) = await World.ManagerAsync("Менеджер", World.SiteA,
            WorkModule.DevicesManage, WorkModule.Assign, WorkModule.SitesAll);
        using var phone = host.CreateClient();
        var employee = await World.EmployeeAsync("Разовая работа");
        await ConnectAsync(office, phone, employee);
        var root = $"/api/work/daily-assignments/extra-sites/{World.SiteA}";
        var row = Guid.NewGuid();
        using var made = await PutAsync(office, $"{root}/employees/{employee}/dates/{Day16}/manual/{row}",
            "0", new { workTypeId = World.WorkType });
        made.EnsureSuccessStatusCode();
        var version = Version(await JsonAsync(made));
        var request = $"{AssignmentRead}?date={Day16}&extraSiteAssignments=true";
        var snapshot = phone.GetFromJsonAsync<JsonElement>(request);
        using var removed = await PutAsync(office, $"{root}/manual/{row}", version, new { excluded = true });
        removed.EnsureSuccessStatusCode();
        var groups = (await snapshot).GetProperty("items").EnumerateArray().ToArray();
        Assert.Empty((await phone.GetFromJsonAsync<JsonElement>(request)).GetProperty("items").EnumerateArray());
        if (groups.Length == 0) return;
        var issued = Assert.Single(Assert.Single(groups).GetProperty("items").EnumerateArray());
        var proof = issued.GetProperty("assignmentProof").GetString();
        using var received = await SendAsync(phone, HttpMethod.Post, $"{AssignmentReports}/extra", "0", new
        {
            id = Guid.NewGuid(), constructionId = World.SiteA, date = Day16, shift = "day", hours = 8,
            changeId = Guid.NewGuid(), lines = new[] { new { id = Guid.NewGuid(), workTypeId = World.WorkType,
                unitId = World.Unit, volume = 65m, dailyAssignmentId = row, assignmentProof = proof } },
        });
        Assert.Equal(row, ReadLink(await ReadAsync(received, HttpStatusCode.Created)));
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
