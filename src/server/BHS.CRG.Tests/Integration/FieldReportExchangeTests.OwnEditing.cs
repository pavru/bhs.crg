using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Modules.Work.Data;
using BHS.CRG.Modules.Work.Endpoints;
using BHS.CRG.Modules.Work.Review;
using static BHS.CRG.Tests.Integration.FieldReportClient;
using static BHS.CRG.Tests.Integration.ReviewWorld;
using static BHS.CRG.Tests.Integration.WorkPeriodWorld;

namespace BHS.CRG.Tests.Integration;

public sealed partial class FieldReportExchangeTests
{
    [Theory]
    [InlineData(false, "draft")]
    [InlineData(false, "returned")]
    [InlineData(false, "submitted")]
    [InlineData(false, "accepted")]
    [InlineData(true, "draft")]
    [InlineData(true, "returned")]
    [InlineData(true, "submitted")]
    [InlineData(true, "accepted")]
    public async Task Own_edit_reuses_the_report_and_reopens_only_a_changed_accepted_report(bool field, string status)
    {
        await World.SeedAsync();
        var (employee, installer) = await World.InstallerAsync("Монтажник");
        using var web = installer;
        using var office = await ManagerAsync();
        using var phone = host.CreateClient();
        if (field) await ConnectAsync(office, phone, employee);
        var client = new FieldReportClient(phone);
        var (id, lineId) = (Guid.NewGuid(), Guid.NewGuid());
        var url = $"{ReportEndpoints.Path}/{id}";
        var initial = World.Draft(id, World.SiteA, lineId: lineId);
        using var created = await web.PostAsJsonAsync(ReportEndpoints.Path, initial);
        var previous = await ReadAsync(created, HttpStatusCode.Created);
        if (status != "draft")
        {
            using var submitted = await SubmissionTests.SubmitAsync(web, url, Version(previous), Evening16);
            previous = await ReadAsync(submitted, HttpStatusCode.OK);
        }
        if (status is "accepted" or "returned")
        {
            using var decided = status == "accepted"
                ? await AcceptAsync(office, id, Version(previous))
                : await ReturnAsync(office, id, Version(previous), "Уточнить объём");
            previous = await ReadAsync(decided, HttpStatusCode.OK);
        }
        Assert.Equal(status, previous.GetProperty("status").GetString());

        if (status == "accepted")
        {
            using var identical = await Put(Version(previous), World.Draft(id, World.SiteA, lineId: lineId,
                changeId: Guid.NewGuid()));
            previous = await ReadAsync(identical, HttpStatusCode.OK);
            Assert.Equal("accepted", previous.GetProperty("status").GetString());
            Assert.DoesNotContain(await _period.Review.EntriesAsync(id), e => e.Kind == ReportJournalKinds.AcceptedChanged);
        }

        if (status is "submitted" or "accepted")
        {
            using var wrongKey = await Put(Version(previous), World.Draft(id, World.SiteA, lineId: lineId, shift: "night",
                changeId: Guid.NewGuid()));
            Assert.Equal(HttpStatusCode.Conflict, wrongKey.StatusCode);
        }

        var edit = World.Draft(id, World.SiteA, lineId: lineId, volume: 95m, changeId: Guid.NewGuid());
        using var result = await Put(Version(previous), edit);
        var current = await ReadAsync(result, HttpStatusCode.OK);
        Assert.Equal(status == "accepted" ? "submitted" : status, current.GetProperty("status").GetString());
        foreach (var name in new[] { "id", "constructionId", "date", "shift" })
            Assert.True(JsonElement.DeepEquals(previous.GetProperty(name), current.GetProperty(name)), name);
        var row = Assert.Single(current.GetProperty("lines").EnumerateArray());
        Assert.Equal(lineId, row.GetProperty("id").GetGuid());
        Assert.Equal(95m, row.GetProperty("volume").GetDecimal());
        Assert.NotEqual(Version(previous), Version(current));
        Assert.Equal(1, await World.ReportCountAsync());
        var journal = await _period.Review.EntriesAsync(id);
        if (status == "accepted")
        {
            Assert.Single(journal, e => e.Kind == ReportJournalKinds.AcceptedChanged);
            var queue = await office.GetFromJsonAsync<JsonElement>(ReviewQueue.Path + "?mark=accepted-changed");
            Assert.Equal(id, Assert.Single(queue.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
        }
        else Assert.DoesNotContain(journal, e => e.Kind == ReportJournalKinds.AcceptedChanged);

        Task<HttpResponseMessage> Put(string? version, object body) => field
            ? client.ChangeAsync(id, version, body)
            : ReportWorld.PutAsync(web, url, version, body);
    }

    [Fact]
    public async Task Replacement_grace_allows_accepted_report_correction_after_reopening_without_read_access()
    {
        await World.SeedAsync();
        var (employee, installer) = await World.InstallerAsync("Монтажник");
        using var web = installer;
        using var office = await ManagerAsync();
        using var phone = host.CreateClient();
        using var closer = await _period.CloserAsync();
        var credentials = await ConnectAsync(office, phone, employee);
        var field = new FieldReportClient(phone);
        var (id, lineId) = (Guid.NewGuid(), Guid.NewGuid());
        var accepted = await _period.AcceptedAsync(web, office, id, World.SiteA, lineId: lineId);
        var version = Version(accepted);
        var edit = World.Draft(id, World.SiteA, date: OctoberEnd, lineId: lineId, volume: 95m, changeId: Guid.NewGuid());

        try
        {
            host.ClosureTime = AssignmentHost.Now.AddDays(1);
            await CloseAsync(closer);
            await RefusedAsync(field.ChangeAsync(id, version, edit), HttpStatusCode.Conflict, "period-closed");
            await RevokeAsync(office, credentials, "replacement");
            await RefusedAsync(field.GetAsync(id), HttpStatusCode.Forbidden, "device-revoked");
            await RefusedAsync(field.ChangeAsync(id, version, edit), HttpStatusCode.Conflict, "period-closed");

            await ReopenCompanyAsync(closer);
            await RefusedAsync(field.GetAsync(id), HttpStatusCode.Forbidden, "device-revoked");
            using var recorded = await field.ChangeAsync(id, version, edit);
            var current = await ReadAsync(recorded, HttpStatusCode.OK);
            Assert.Equal("submitted", current.GetProperty("status").GetString());
            Assert.False(current.GetProperty("periodClosed").GetBoolean());
            Assert.False(current.TryGetProperty("lastReturn", out _));
            Assert.Equal(95m, current.GetProperty("lines")[0].GetProperty("volume").GetDecimal());
            Assert.Single(await _period.Review.EntriesAsync(id), e => e.Kind == ReportJournalKinds.AcceptedChanged);
        }
        finally { host.ClosureTime = null; }
    }

    [Fact]
    public async Task Field_edit_detects_concurrent_acceptance_and_replays_its_own_save_after_period_closes()
    {
        await World.SeedAsync();
        var (employee, installer) = await World.InstallerAsync("Монтажник");
        using var web = installer;
        using var office = await ManagerAsync();
        using var phone = host.CreateClient();
        using var closer = await _period.CloserAsync();
        await ConnectAsync(office, phone, employee);
        var field = new FieldReportClient(phone);
        var (id, lineId) = (Guid.NewGuid(), Guid.NewGuid());
        var submitted = await _period.Review.SubmittedAsync(web, id, World.SiteA, OctoberEnd, lineId);
        using var acceptedReply = await AcceptAsync(office, id, Version(submitted));
        var accepted = await ReadAsync(acceptedReply, HttpStatusCode.OK);
        var edit = World.Draft(id, World.SiteA, date: OctoberEnd, lineId: lineId, volume: 95m, changeId: Guid.NewGuid());
        var before = (await World.ChangesAsync(id)).Count;

        await RefusedAsync(field.ChangeAsync(id, null, edit), HttpStatusCode.BadRequest, "invalid-request");
        await RefusedAsync(field.ChangeAsync(id, Version(submitted), edit), HttpStatusCode.Conflict, "version-conflict");
        Assert.Equal(before, (await World.ChangesAsync(id)).Count);

        var (otherEmployee, otherInstaller) = await World.InstallerAsync("Другой монтажник");
        using var otherWeb = otherInstaller;
        using var otherPhone = host.CreateClient();
        await ConnectAsync(office, otherPhone, otherEmployee);
        await RefusedAsync(new FieldReportClient(otherPhone).ChangeAsync(id, Version(accepted), edit),
            HttpStatusCode.NotFound, "report-not-found");
        using var hidden = await ReportWorld.PutAsync(otherWeb, $"{Reports}/{id}", Version(accepted), edit);
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        var (_, noRight) = await World.Assignments.UserAsync("Нет права правки");
        using var denied = await ReportWorld.PutAsync(noRight, $"{Reports}/{id}", Version(accepted), edit);
        using var invalidScheme = await new FieldReportClient(noRight).ChangeAsync(id, Version(accepted), edit);
        noRight.Dispose();
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, invalidScheme.StatusCode);
        Assert.Equal(before, (await World.ChangesAsync(id)).Count);

        using var recorded = await field.ChangeAsync(id, Version(accepted), edit);
        var current = await ReadAsync(recorded, HttpStatusCode.OK);
        Assert.Equal("submitted", current.GetProperty("status").GetString());
        using var rereviewed = await AcceptAsync(office, id, Version(current));
        var latest = await ReadAsync(rereviewed, HttpStatusCode.OK);
        try
        {
            host.ClosureTime = AssignmentHost.Now.AddDays(1);
            await CloseAsync(closer);
            var newEdit = World.Draft(id, World.SiteA, date: OctoberEnd, lineId: lineId, volume: 88m, changeId: Guid.NewGuid());
            await RefusedAsync(field.ChangeAsync(id, Version(latest), newEdit), HttpStatusCode.Conflict, "period-closed");
            using var replayReply = await field.ChangeAsync(id, Version(accepted), edit);
            var replay = await ReadAsync(replayReply, HttpStatusCode.OK);
            Assert.True(replay.GetProperty("replayed").GetBoolean());
            Assert.True(replay.GetProperty("periodClosed").GetBoolean());
            Assert.Equal(Version(latest), Version(replay));
            Assert.Equal("accepted", replay.GetProperty("status").GetString());
            Assert.Equal(95m, replay.GetProperty("lines")[0].GetProperty("volume").GetDecimal());
            Assert.Equal(before + 2, (await World.ChangesAsync(id)).Count);
            Assert.Single(await _period.Review.EntriesAsync(id), e => e.Kind == ReportJournalKinds.AcceptedChanged);
        }
        finally { host.ClosureTime = null; }
    }
}
