using System.Net;
using System.Net.Http.Json;
using BHS.CRG.Application.Documents;
using BHS.CRG.Modules.Ports;
using BHS.CRG.Modules.Work.DailyAssignments;
using BHS.CRG.Modules.Work.Data;
using BHS.CRG.Modules.Work.Review;
using BHS.CRG.Tests.Work;
using Microsoft.Extensions.DependencyInjection;
using static BHS.CRG.Tests.Integration.FieldReportClient;
using static BHS.CRG.Tests.Integration.ReviewWorld;

namespace BHS.CRG.Tests.Integration;

public sealed partial class FieldReportExchangeTests
{
    [Theory]
    [InlineData("type")]
    [InlineData("section")]
    [InlineData("delete")]
    public async Task Field_own_edit_detaches_incompatible_fact_and_recomputes_assignment_totals(string edit)
    {
        await World.SeedAsync();
        var (employee, installer) = await World.InstallerAsync("Монтажник");
        using var web = installer;
        using var manager = await ManagerAsync();
        using var phone = host.CreateClient();
        await ConnectAsync(manager, phone, employee);
        var field = new FieldReportClient(phone);
        var path = WorkPeriodWorld.Reports;
        var (reportId, changedId, retainedId, photoId, scheduleId) =
            (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var section = (await new WorkTypeSeed(host).SendAsync(new CreateSectionCommand(World.SiteA, "Корпус"))).Id;
        var day = AssignmentWorld.Day(ReportWorld.Day16);
        var scheduled = DailyAssignmentDecision.FromProof(
            new(Guid.NewGuid(), employee, World.SiteA, day, null, scheduleId, World.WorkType, null, World.Unit, "Кабель"),
            scheduleId);
        var manual = DailyAssignmentDecision.Manual(employee, World.SiteA, day, World.WorkType, null, World.Unit, "Обход");
        using var scope = host.Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<WorkDbContext>();
        db.DailyAssignmentDecisions.AddRange(scheduled, manual);
        await db.SaveChangesAsync();

        object Row(Guid id, Guid type, Guid? sectionId, Guid? dailyAssignmentId, decimal volume, bool withPhoto = false) => new
        {
            id, workTypeId = type, unitId = World.Unit, sectionId, dailyAssignmentId, volume,
            location = "оси 3–4", photos = withPhoto ? new[] { new { id = photoId } } : [],
        };
        object Body(params object[] lines) => new
        {
            id = reportId, constructionId = World.SiteA, date = ReportWorld.Day16, shift = "day", hours = 8,
            lines, changeId = Guid.NewGuid(),
        };
        async Task<DailyAssignmentFacts> FactsAsync() =>
            await services.GetRequiredService<ReportReads>().DailyAssignmentFactsForSiteAsync(World.SiteA,
                [scheduleId], [scheduled.Id, manual.Id], services.GetRequiredService<IModulePlanItems>(), CancellationToken.None);

        using var created = await web.PostAsJsonAsync(path, Body(
            Row(changedId, World.WorkType, null, scheduled.Id, 10, true),
            Row(retainedId, World.WorkType, null, manual.Id, 7)));
        var draft = await ReadAsync(created, HttpStatusCode.Created);
        using var submittedReply = await field.SubmitAsync(reportId, Version(draft), Guid.NewGuid(), Evening16);
        var submitted = await ReadAsync(submittedReply, HttpStatusCode.OK);
        using var acceptedReply = await AcceptAsync(manager, reportId, Version(submitted));
        var accepted = await ReadAsync(acceptedReply, HttpStatusCode.OK);
        var before = await FactsAsync();
        Assert.Equal(new DailyAssignmentAmounts(10, 0), before.ByWork[scheduleId]);
        Assert.Equal(new DailyAssignmentAmounts(10, 0), before.ByAssignment[scheduled.Id]);
        Assert.Equal(new DailyAssignmentAmounts(7, 0), before.ByAssignment[manual.Id]);

        var retained = Row(retainedId, World.WorkType, null, null, 9);
        var changed = Row(changedId, edit == "type" ? World.WorkTypeNeedsPlace : World.WorkType,
            edit == "section" ? section : null, null, 10, true);
        using var saved = await field.ChangeAsync(reportId, Version(accepted),
            edit == "delete" ? Body(retained) : Body(changed, retained));
        var current = await ReadAsync(saved, HttpStatusCode.OK);
        Assert.Equal("submitted", current.GetProperty("status").GetString());
        var rows = current.GetProperty("lines").EnumerateArray().ToArray();
        Assert.Equal(edit == "delete" ? 1 : 2, rows.Length);
        var kept = Assert.Single(rows, row => row.GetProperty("id").GetGuid() == retainedId);
        Assert.True(kept.TryGetProperty("assignment", out var link)
            && link.ValueKind == System.Text.Json.JsonValueKind.Object
            && link.GetProperty("dailyAssignmentId").GetGuid() == manual.Id, current.GetRawText());
        if (edit != "delete")
        {
            var replaced = Assert.Single(rows, row => row.GetProperty("id").GetGuid() == changedId);
            Assert.False(replaced.TryGetProperty("assignment", out var dropped)
                && dropped.ValueKind == System.Text.Json.JsonValueKind.Object);
        }
        else
            await RefusedAsync(FieldPhotoOutboxTests.UploadAsync(phone, reportId, changedId, photoId, []),
                HttpStatusCode.Gone, "photo-removed");

        var after = await FactsAsync();
        Assert.False(after.ByWork.ContainsKey(scheduleId));
        Assert.False(after.ByAssignment.ContainsKey(scheduled.Id));
        Assert.Equal(new DailyAssignmentAmounts(0, 9), after.ByAssignment[manual.Id]);
        Assert.Single(await _period.Review.EntriesAsync(reportId), e => e.Kind == ReportJournalKinds.AcceptedChanged);

        using var acceptedAgain = await AcceptAsync(manager, reportId, Version(current));
        await ReadAsync(acceptedAgain, HttpStatusCode.OK);
        var published = await FactsAsync();
        Assert.Equal(new DailyAssignmentAmounts(9, 0), published.ByAssignment[manual.Id]);
        Assert.Empty(published.ByWork);
    }
}
