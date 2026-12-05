using System.Net;
using System.Text.Json;
using BHS.CRG.Modules.Work.Data;
using BHS.CRG.Modules.Work.Endpoints;
using Microsoft.Extensions.DependencyInjection;
using static BHS.CRG.Tests.Integration.FieldReportClient;
using static BHS.CRG.Tests.Integration.ReviewWorld;

namespace BHS.CRG.Tests.Integration;

public sealed partial class FieldReportExchangeTests
{
    [Fact]
    public async Task Last_return_survives_resubmission_acceptance_and_a_fresh_feed()
    {
        await World.SeedAsync();
        var (employee, installer) = await World.InstallerAsync("Монтажник");
        using var web = installer;
        using var office = await ManagerAsync();
        using var phone = host.CreateClient();
        using var freshPhone = host.CreateClient();
        using var foreignPhone = host.CreateClient();
        await ConnectAsync(office, phone, employee);
        await ConnectAsync(office, freshPhone, employee);
        var stranger = await World.EmployeeAsync("Другой монтажник");
        await ConnectAsync(office, foreignPhone, stranger);
        var field = new FieldReportClient(phone);
        var fresh = new FieldReportClient(freshPhone);
        var foreign = new FieldReportClient(foreignPhone);
        var (id, lineId) = (Guid.NewGuid(), Guid.NewGuid());
        var when = Evening16.ToUniversalTime();
        const string firstComment = "Уточнить объём первой оси";
        const string secondComment = "Уточнить объём второй оси";

        try
        {
            host.ReportTime = when;
            var draft = await ResponseAsync(field.CreateAsync(World.Draft(id, World.SiteA, lineId: lineId,
                changeId: Guid.NewGuid())), HttpStatusCode.Created);
            Assert.Equal(JsonValueKind.Null, draft.GetProperty("lastReturn").ValueKind);
            var report = await ResponseAsync(field.SubmitAsync(id, Version(draft), Guid.NewGuid(), when));
            Assert.Equal(JsonValueKind.Null, report.GetProperty("lastReturn").ValueKind);

            var firstReturnAt = when.AddMinutes(1);
            host.ReportTime = firstReturnAt;
            var returned = await ResponseAsync(ReturnAsync(office, id, Version(report), firstComment));
            Assert.False(returned.TryGetProperty("lastReturn", out _));
            var fieldReturned = await ResponseAsync(field.GetAsync(id));
            Assert.Equal(firstComment, fieldReturned.GetProperty("returnComment").GetString());
            CheckReturn(fieldReturned, firstComment, firstReturnAt);

            host.ReportTime = when.AddMinutes(2);
            var edited = await ResponseAsync(field.ChangeAsync(id, Version(returned),
                World.Draft(id, World.SiteA, hours: 9, lineId: lineId, changeId: Guid.NewGuid())));
            CheckReturn(edited, firstComment, firstReturnAt);
            Assert.Equal(9m, edited.GetProperty("hours").GetDecimal());
            Assert.NotEqual(firstReturnAt, edited.GetProperty("updatedAt").GetDateTimeOffset());

            var resubmit = Guid.NewGuid();
            host.ReportTime = when.AddMinutes(3);
            var resubmitted = await ResponseAsync(field.SubmitAsync(id, Version(edited), resubmit, host.ReportTime));
            var since = report.GetProperty("seq").GetInt64();
            CheckReturn(Assert.Single((await field.FeedAsync(since)).GetProperty("items").EnumerateArray()),
                firstComment, firstReturnAt);
            Assert.Equal(JsonValueKind.Null, resubmitted.GetProperty("returnComment").ValueKind);
            CheckReturn(resubmitted, firstComment, firstReturnAt);

            var secondReturnAt = when.AddMinutes(4);
            host.ReportTime = secondReturnAt;
            var again = await ResponseAsync(ReturnAsync(office, id, Version(resubmitted), secondComment));
            var replay = await ResponseAsync(field.SubmitAsync(id, Version(edited), resubmit, when.AddMinutes(3)));
            Assert.True(replay.GetProperty("replayed").GetBoolean());
            CheckReturn(replay, secondComment, secondReturnAt);

            // Снимок первой повторной подачи не должен заимствовать следующее событие.
            await using var scope = host.Services.CreateAsyncScope();
            var reads = scope.ServiceProvider.GetRequiredService<ReportReads>();
            var oldReturns = await reads.LastReturnsAsync(ReportViewer.Own(employee), [id],
                resubmitted.GetProperty("seq").GetInt64(), CancellationToken.None);
            Assert.Equal(new ReportReturn(firstComment, firstReturnAt), oldReturns[id]);
            Assert.Empty(await reads.LastReturnsAsync(ReportViewer.Own(stranger), [id], null, CancellationToken.None));

            host.ReportTime = when.AddMinutes(5);
            var submittedAgain = await ResponseAsync(field.SubmitAsync(id, Version(again), Guid.NewGuid(), host.ReportTime));
            await ResponseAsync(AcceptAsync(office, id, Version(submittedAgain)));
            // Вторая запись делает начальную выдачу пакетной. У неё истории нет.
            var otherId = Guid.NewGuid();
            await ResponseAsync(field.CreateAsync(World.Draft(otherId, World.SiteB, changeId: Guid.NewGuid())), HttpStatusCode.Created);
            var feed = await fresh.FeedAsync();
            Assert.True(feed.GetProperty("supportsReturnHistory").GetBoolean());
            var items = feed.GetProperty("items").EnumerateArray().ToDictionary(item => item.GetProperty("id").GetGuid());
            Assert.Equal("accepted", items[id].GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, items[id].GetProperty("returnComment").ValueKind);
            CheckReturn(items[id], secondComment, secondReturnAt);
            CheckReturn(await ResponseAsync(fresh.GetAsync(id)), secondComment, secondReturnAt);
            Assert.Equal(JsonValueKind.Null, items[otherId].GetProperty("lastReturn").ValueKind);
            var empty = await fresh.FeedAsync(feed.GetProperty("cursor").GetInt64());
            Assert.True(empty.GetProperty("supportsReturnHistory").GetBoolean());
            Assert.Empty(empty.GetProperty("items").EnumerateArray());
            using var refused = await foreign.GetAsync(id);
            Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
            Assert.Empty((await foreign.FeedAsync()).GetProperty("items").EnumerateArray());

            var entry = (await _period.Review.EntriesAsync(id)).Last(e => e.Kind == ReportJournalKinds.Returned);
            Assert.Equal(secondReturnAt, entry.ServerTime);
            Assert.Equal(secondComment, entry.Comment);
            var audits = await _period.Review.CoreRecordsAsync(ReportActions.Returned.Code, id);
            Assert.Equal(2, audits.Count);
            Assert.DoesNotContain(secondComment, JsonSerializer.Serialize(audits));
            Assert.DoesNotContain(secondComment, JsonSerializer.Serialize(await BellAsync(web)));
        }
        finally { host.ReportTime = null; }
    }

    private static async Task<JsonElement> ResponseAsync(Task<HttpResponseMessage> request, HttpStatusCode code = HttpStatusCode.OK)
    {
        using var response = await request;
        return await ReadAsync(response, code);
    }

    private static void CheckReturn(JsonElement report, string comment, DateTimeOffset at)
    {
        var lastReturn = report.GetProperty("lastReturn");
        Assert.Equal(comment, lastReturn.GetProperty("comment").GetString());
        Assert.Equal(at, lastReturn.GetProperty("returnedAt").GetDateTimeOffset());
    }
}
