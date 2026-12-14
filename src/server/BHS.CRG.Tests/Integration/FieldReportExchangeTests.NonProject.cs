using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Application.Documents;
using BHS.CRG.Domain.Activity;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Modules.Work;
using BHS.CRG.Modules.Work.Data;
using BHS.CRG.Modules.Work.Endpoints;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static BHS.CRG.Tests.Integration.FieldReportClient;
using static BHS.CRG.Tests.Integration.ReportWorld;
using static BHS.CRG.Tests.Integration.ReviewWorld;

namespace BHS.CRG.Tests.Integration;

public sealed partial class FieldReportExchangeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NonProject_edits_after_submission_are_marked_and_audited_once(bool field)
    {
        await World.SeedAsync();
        var (_, reviewer) = await World.ManagerAsync("Руководитель", World.SiteA,
            WorkModule.DevicesManage, WorkModule.NonProjectReview, WorkModule.SitesAll);
        var (employee, installer) = await World.InstallerAsync("Монтажник");
        using var phone = host.CreateClient();

        var id = Guid.NewGuid();
        var line = Guid.NewGuid();
        var removed = Guid.NewGuid();
        var web = $"/api/work/nonproject/reports/{id}";
        var path = field ? $"/api/field/v1/nonproject/reports/{id}" : web;
        var client = field ? phone : installer;
        object Draft(decimal volume, bool changed = false) => new
        {
            date = Day16, shift = "day", hours = 2m, changeId = Guid.NewGuid(),
            lines = changed
                ? new object[] { new { id = line, workTypeId = World.WorkTypeNeedsPlace, volume } }
                : new object[] { new { id = line, workTypeId = World.WorkType, volume }, new { id = removed, description = "Склад" } },
        };

        var time = new DateTimeOffset(2026, 11, 17, 1, 0, 0, TimeSpan.Zero);
        host.ModuleTime = time;
        try
        {
            if (field) await ConnectAsync(reviewer, phone, employee);
            using var created = await SendAsync(client, HttpMethod.Put, path, "0", Draft(10));
            var draft = await ReadAsync(created, HttpStatusCode.Created);
            using var submitted = await SendAsync(client, HttpMethod.Post, path + "/submit", Version(draft),
                new { changeId = Guid.NewGuid() });
            var pending = await ReadAsync(submitted, HttpStatusCode.OK);
            host.ModuleTime = time.AddMinutes(1);
            var unchanged = Draft(10);
            using var resaved = await SendAsync(client, HttpMethod.Put, path, Version(pending), unchanged);
            var resavedBody = await ReadAsync(resaved, HttpStatusCode.OK);
            Assert.Empty(resavedBody.GetProperty("marks").EnumerateArray());
            using var duplicate = await SendAsync(client, HttpMethod.Put, path, Version(pending), unchanged);
            Assert.True((await ReadAsync(duplicate, HttpStatusCode.OK)).GetProperty("replayed").GetBoolean());

            host.ModuleTime = time.AddMinutes(2);
            var edit = Draft(12, changed: true);
            using var edited = await SendAsync(client, HttpMethod.Put, path, Version(resavedBody), edit);
            var saved = await ReadAsync(edited, HttpStatusCode.OK);
            using var retried = await SendAsync(client, HttpMethod.Put, path, Version(resavedBody), edit);
            Assert.True((await ReadAsync(retried, HttpStatusCode.OK)).GetProperty("replayed").GetBoolean());

            Assert.Equal("м", Assert.Single(saved.GetProperty("lines").EnumerateArray()).GetProperty("unitName").GetString());
            var queue = await reviewer.GetFromJsonAsync<JsonElement>("/api/work/nonproject/reports/queue");
            var report = Assert.Single(queue.GetProperty("items").EnumerateArray());
            Assert.Contains(report.GetProperty("marks").EnumerateArray(), m => m.GetProperty("code").GetString() == "edited-after-submit");
            var journal = await reviewer.GetFromJsonAsync<JsonElement>(web + "/journal");
            var adjustment = Assert.Single(journal.GetProperty("items").EnumerateArray(), item => item.GetProperty("afterSubmission").GetBoolean());
            var changes = adjustment.GetProperty("changes").EnumerateArray().ToArray();
            var kind = Assert.Single(changes, c => c.GetProperty("field").GetString() == "workTypeId");
            Assert.Equal(line, kind.GetProperty("line").GetGuid());
            Assert.Equal(1, kind.GetProperty("lineNumber").GetInt32());
            Assert.Equal("Прокладка кабеля", kind.GetProperty("beforeLabel").GetString());
            Assert.Equal("Монтаж лотка", kind.GetProperty("afterLabel").GetString());
            var removedDescription = Assert.Single(changes, c => c.GetProperty("field").GetString() == "workDescription");
            Assert.Equal(removed, removedDescription.GetProperty("line").GetGuid());
            Assert.Equal(2, removedDescription.GetProperty("lineNumber").GetInt32());
            Assert.Equal("Склад", removedDescription.GetProperty("lineTitle").GetString());

            using var scope = host.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var target = id.ToString();
            var entries = await db.ActivityRecords.AsNoTracking().Where(r => r.TargetId == target).ToListAsync();
            var entry = Assert.Single(entries);
            Assert.Equal(ReportActions.EditedAfterSubmission.Code, entry.Action);
            Assert.Equal("Монтажник", entry.ActorName);
            Assert.Equal(time.AddMinutes(2), entry.OccurredAt);
            Assert.Equal(ActivityChannel.Ui.Code, entry.Channel);
            Assert.Contains("volume", entry.After);
            Assert.Contains("workTypeId", entry.After);
            Assert.Contains("Вне проекта", entry.TargetLabel);
        }
        finally { host.ModuleTime = null; }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NonProject_assignment_keeps_issued_unit_after_catalog_change(bool field)
    {
        await World.SeedAsync();
        var (_, manager) = await World.ManagerAsync("Менеджер", World.SiteA,
            WorkModule.DevicesManage, WorkModule.NonProjectAssign, WorkModule.SitesAll, CorePermissions.WorkTypesEdit);
        var (employee, installer) = await World.InstallerAsync("Монтажник");
        using var phone = host.CreateClient();
        if (field) await ConnectAsync(manager, phone, employee);

        var assignment = Guid.NewGuid();
        var assignmentPath = $"/api/work/nonproject/assignments/{assignment}";
        using var issuedResponse = await PutAsync(manager, assignmentPath, "0",
            new { employeeId = employee, date = Day16, workTypeId = World.WorkType });
        var issued = await ReadAsync(issuedResponse, HttpStatusCode.OK);
        string? proof = null;
        if (field)
        {
            var tasks = await phone.GetFromJsonAsync<JsonElement>($"/api/field/v1/nonproject/assignments?date={Day16}");
            proof = Assert.Single(tasks.GetProperty("items").EnumerateArray()).GetProperty("assignmentProof").GetString();
            Assert.False(string.IsNullOrEmpty(proof));
        }

        var seed = new WorkTypeSeed(host);
        var source = (await seed.SendAsync(new GetCommonDataEntryQuery(World.Unit)))!;
        var work = (await seed.SendAsync(new GetCommonDataEntryQuery(World.WorkType)))!;
        var next = await seed.RecordAsync(source.CompositeTypeId, "шт");
        using var changed = await PutAsync(manager, $"/api/work-types/{work.Id}", work.Version, new
        {
            displayName = work.DisplayName,
            data = WorkTypeSeed.WorkTypeData("01.02", work.DisplayName!, next),
        });
        await ReadAsync(changed, HttpStatusCode.OK);
        if (field)
        {
            using var cancelled = await SendAsync(manager, HttpMethod.Post, assignmentPath + "/cancel", Version(issued), null);
            await ReadAsync(cancelled, HttpStatusCode.OK);
        }

        var id = Guid.NewGuid();
        var reportPath = field ? $"/api/field/v1/nonproject/reports/{id}" : $"/api/work/nonproject/reports/{id}";
        using var saved = await SendAsync(field ? phone : installer, HttpMethod.Put, reportPath, "0", new
        {
            date = Day16, shift = "day", hours = 2m, changeId = Guid.NewGuid(),
            lines = new object[]
            {
                new { id = Guid.NewGuid(), workTypeId = World.WorkType, unitId = World.Unit, volume = 12m,
                    dailyAssignmentId = assignment, assignmentProof = proof },
                new { id = Guid.NewGuid(), workTypeId = World.WorkType, unitId = next.Id, volume = 3m },
            },
        });
        var lines = (await ReadAsync(saved, HttpStatusCode.Created)).GetProperty("lines").EnumerateArray().ToArray();
        Assert.Equal(World.Unit, lines[0].GetProperty("unitId").GetGuid());
        Assert.Equal("м", lines[0].GetProperty("unitName").GetString());
        Assert.Equal(assignment, lines[0].GetProperty("dailyAssignmentId").GetGuid());
        Assert.Equal(field, lines[0].GetProperty("assignmentCancelled").GetBoolean());
        Assert.Equal(next.Id, lines[1].GetProperty("unitId").GetGuid());
        Assert.Equal("шт", lines[1].GetProperty("unitName").GetString());
    }

    [Fact]
    public async Task NonProject_restoring_a_line_deleted_in_web_requires_its_assignment_proof()
    {
        await World.SeedAsync();
        var (_, manager) = await World.ManagerAsync("Менеджер", World.SiteA,
            WorkModule.DevicesManage, WorkModule.NonProjectAssign, WorkModule.SitesAll);
        var (employee, installer) = await World.InstallerAsync("Монтажник");
        await World.Assignments.AssignedAsync(employee, World.SiteA, AssignmentKind.Installer, Day16, Day16);
        using var phone = host.CreateClient();
        await ConnectAsync(manager, phone, employee);

        var assignment = Guid.NewGuid();
        var assignmentPath = $"/api/work/nonproject/assignments/{assignment}";
        using var issue = await PutAsync(manager, assignmentPath, "0",
            new { employeeId = employee, date = Day16, workTypeId = World.WorkType });
        var issued = await ReadAsync(issue, HttpStatusCode.OK);
        var tasks = await phone.GetFromJsonAsync<JsonElement>($"/api/field/v1/nonproject/assignments?date={Day16}");
        var proof = Assert.Single(tasks.GetProperty("items").EnumerateArray()).GetProperty("assignmentProof").GetString();
        Assert.False(string.IsNullOrEmpty(proof));

        var id = Guid.NewGuid();
        var row = Guid.NewGuid();
        var web = $"/api/work/nonproject/reports/{id}";
        var field = $"/api/field/v1/nonproject/reports/{id}";
        var other = new { id = Guid.NewGuid(), description = "Склад" };
        object Linked(int volume, string? assignmentProof = null) => new
        {
            id = row, dailyAssignmentId = assignment, workTypeId = World.WorkType, unitId = World.Unit, volume, assignmentProof,
        };
        object Draft(params object[] lines) => new { date = Day16, shift = "day", hours = 2m, changeId = Guid.NewGuid(), lines };
        using var created = await PutAsync(installer, web, "0", Draft(other, Linked(1)));
        var initial = Version(await ReadAsync(created, HttpStatusCode.Created));
        using var deleted = await PutAsync(installer, web, initial, Draft(other));
        var current = Version(await ReadAsync(deleted, HttpStatusCode.OK));
        await RefusedAsync(SendAsync(phone, HttpMethod.Put, field, initial, Draft(other, Linked(3))),
            HttpStatusCode.Conflict, "version-conflict");
        await RefusedAsync(SendAsync(phone, HttpMethod.Put, field, current, Draft(other, Linked(3))),
            HttpStatusCode.BadRequest, "assignment-link-invalid");

        using var cancel = await SendAsync(manager, HttpMethod.Post, $"{assignmentPath}/cancel", Version(issued), null);
        cancel.EnsureSuccessStatusCode();
        var restored = Draft(other, Linked(3, proof));
        using var saved = await SendAsync(phone, HttpMethod.Put, field, current, restored);
        var result = await ReadAsync(saved, HttpStatusCode.OK);
        var linked = Assert.Single(result.GetProperty("lines").EnumerateArray(), l => l.GetProperty("id").GetGuid() == row);
        Assert.Equal(assignment, linked.GetProperty("dailyAssignmentId").GetGuid());
        Assert.Equal(3m, linked.GetProperty("volume").GetDecimal());
        Assert.True(linked.GetProperty("assignmentCancelled").GetBoolean());
        using var retry = await SendAsync(phone, HttpMethod.Put, field, current, restored);
        var replay = await ReadAsync(retry, HttpStatusCode.OK);
        Assert.True(replay.GetProperty("replayed").GetBoolean());
        Assert.Equal(Version(result), Version(replay));
        Assert.Equal(2, replay.GetProperty("lines").GetArrayLength());
    }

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
