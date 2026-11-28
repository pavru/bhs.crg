using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Application.Settings;
using BHS.CRG.Modules.Work;
using BHS.CRG.Modules.Work.Data;
using BHS.CRG.Modules.Work.Unlisted;
using Microsoft.Extensions.DependencyInjection;
using static BHS.CRG.Tests.Integration.FieldReportClient;
using static BHS.CRG.Tests.Integration.ReviewWorld;

namespace BHS.CRG.Tests.Integration;

[Collection(AssignmentHost.Collection)]
public sealed class UnlistedReportDeliveryTests(AssignmentHost host)
{
    private readonly ReportWorld _world = new(host);

    [Fact]
    public async Task Night_without_site_keeps_company_window_and_original_identifiers_on_replay()
    {
        await _world.SeedAsync();
        using var cases = JsonDocument.Parse(await File.ReadAllTextAsync(
            RepoPaths.File("src", "server", "BHS.CRG.Modules.Work", "Submission", "SubmissionCases.json")));
        var example = Assert.Single(cases.RootElement.GetProperty("cases").EnumerateArray(),
            item => item.GetProperty("siteZone").ValueKind == JsonValueKind.Null);
        using (var scope = host.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IAppSettingsStore>()
                .SetAsync(AppSettingKeys.CompanyTimeZone, example.GetProperty("companyZone").GetString()!);
        var employee = await _world.EmployeeAsync("Монтажник");
        using var office = await DeviceManagerAsync();
        using var phone = host.CreateClient();
        using var otherPhone = host.CreateClient();
        var first = await ConnectAsync(office, phone, employee);
        await ConnectAsync(office, otherPhone, employee);
        var client = new FieldReportClient(phone);
        var other = new FieldReportClient(otherPhone);
        var id = Guid.NewGuid();
        var line = Guid.NewGuid();
        var custom = Guid.NewGuid();
        var photo = Guid.NewGuid();
        var changeId = Guid.NewGuid();
        var create = Draft(id, line, custom, photo, changeId, "night");
        var created = await SendAsync(client.CreateAsync(create), HttpStatusCode.Created);
        var createRetry = await SendAsync(client.CreateAsync(create), HttpStatusCode.OK);
        Assert.True(createRetry.GetProperty("replayed").GetBoolean());
        Assert.Equal(Version(created), Version(createRetry));
        var edit = Draft(id, line, custom, photo, Guid.NewGuid(), "night");
        var draft = await SendAsync(client.ChangeAsync(id, Version(created), edit), HttpStatusCode.OK);
        var editRetry = await SendAsync(client.ChangeAsync(id, Version(created), edit), HttpStatusCode.OK);
        Assert.True(editRetry.GetProperty("replayed").GetBoolean());
        Assert.Equal(Version(draft), Version(editRetry));
        var cursor = draft.GetProperty("seq").GetInt64();

        // Общий пример SubmissionCases.json: после местной полуночи ещё идёт 16 ноября, ночь.
        var window = example.GetProperty("expect").GetProperty("windowEndsAt").GetDateTimeOffset();
        Assert.Equal(window, draft.GetProperty("windowEndsAt").GetDateTimeOffset());
        var reportedAfterWindow = example.GetProperty("deviceTime").GetDateTimeOffset();
        var submit = Guid.NewGuid();
        await RefusedAsync(client.SubmitAsync(id, null, submit, reportedAfterWindow), HttpStatusCode.BadRequest, "invalid-request");
        var delivered = await SendAsync(client.SubmitAsync(id, Version(draft), submit, reportedAfterWindow), HttpStatusCode.OK);
        Assert.Equal(window, delivered.GetProperty("submittedAt").GetDateTimeOffset());
        Assert.Equal(ReportWorld.Day16, delivered.GetProperty("date").GetString());
        Assert.Equal("night", delivered.GetProperty("shift").GetString());
        Assert.Equal(custom, delivered.GetProperty("lines")[1].GetProperty("id").GetGuid());
        Assert.Equal("Обход трассы", delivered.GetProperty("lines")[1].GetProperty("customName").GetString());
        Assert.Equal(photo, delivered.GetProperty("lines")[1].GetProperty("photos")[0].GetProperty("id").GetGuid());

        var retry = await SendAsync(client.SubmitAsync(id, Version(draft), submit, reportedAfterWindow), HttpStatusCode.OK);
        Assert.True(retry.GetProperty("replayed").GetBoolean());
        Assert.Equal(Version(delivered), Version(retry));
        Assert.Equal(id, FirstItem(await client.FeedAsync(cursor)).GetProperty("id").GetGuid());
        await RefusedAsync(other.GetAsync(id), HttpStatusCode.NotFound, "report-not-found");
        Assert.Empty((await other.FeedAsync()).GetProperty("items").EnumerateArray());
        Assert.Equal(0, await _world.ReportCountAsync());
        using var accept = await office.PostAsJsonAsync($"/api/work/reports/{id}/accept", new { });
        Assert.Equal(HttpStatusCode.NotFound, accept.StatusCode);
        await RevokeAsync(office, first, "lost");
        await RefusedAsync(client.GetAsync(id), HttpStatusCode.Forbidden, "device-revoked");
    }

    [Fact]
    public async Task Both_office_paths_use_the_shift_date_and_do_not_grant_ordinary_global_reader_access()
    {
        await _world.SeedAsync();
        var employee = await _world.EmployeeAsync("Монтажник");
        var (_, sameDate) = await _world.ManagerAsync("Менеджер на дату", _world.SiteA);
        var (later, followingDate) = await _world.ManagerAsync("Менеджер на следующий день", _world.SiteB);
        await _world.Assignments.AssignedAsync(later, _world.SiteA, AssignmentKind.Manager, "2026-11-17", null);
        await _world.Assignments.AssignedAsync(employee, _world.SiteA, AssignmentKind.Installer, "2026-11-16", "2026-11-16");
        using var office = await DeviceManagerAsync();
        using var phone = host.CreateClient();
        await ConnectAsync(office, phone, employee);
        var client = new FieldReportClient(phone);
        var id = Guid.NewGuid();
        var draft = await SendAsync(client.CreateAsync(Draft(id, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "day")),
            HttpStatusCode.Created);
        Assert.Empty((await sameDate.GetFromJsonAsync<JsonElement>(UnlistedOfficeEndpoints.Path)).GetProperty("items").EnumerateArray());
        await SendAsync(client.SubmitAsync(id, Version(draft), Guid.NewGuid()), HttpStatusCode.OK);

        var (_, ordinaryReader) = await _world.Assignments.UserAsync("Все обычные отчёты", WorkModule.ReportRead);
        var (_, administrator) = await _world.Assignments.UserAsync("Чтение без пересечения", WorkModule.UnlistedRead);
        using (sameDate)
        using (followingDate)
        using (ordinaryReader)
        using (administrator)
        {
            Assert.Equal(id, FirstItem(await sameDate.GetFromJsonAsync<JsonElement>(UnlistedOfficeEndpoints.Path)).GetProperty("id").GetGuid());
            var own = await SendAsync(sameDate.GetAsync($"{UnlistedOfficeEndpoints.Path}/{id}"), HttpStatusCode.OK);
            Assert.Equal(id, own.GetProperty("header").GetProperty("id").GetGuid());
            Assert.Empty((await followingDate.GetFromJsonAsync<JsonElement>(UnlistedOfficeEndpoints.Path)).GetProperty("items").EnumerateArray());
            using var hidden = await followingDate.GetAsync($"{UnlistedOfficeEndpoints.Path}/{id}");
            Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
            using var globalQueue = await ordinaryReader.GetAsync(UnlistedOfficeEndpoints.Path);
            using var globalDetail = await ordinaryReader.GetAsync($"{UnlistedOfficeEndpoints.Path}/{id}");
            Assert.Equal(HttpStatusCode.Forbidden, globalQueue.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, globalDetail.StatusCode);

            var admin = await SendAsync(administrator.GetAsync($"{UnlistedOfficeEndpoints.Path}/{id}"), HttpStatusCode.OK);
            Assert.Empty(admin.GetProperty("targets").EnumerateArray());
            Assert.Equal(id, FirstItem(await administrator.GetFromJsonAsync<JsonElement>(UnlistedOfficeEndpoints.Path)).GetProperty("id").GetGuid());

            var unassigned = await _world.EmployeeAsync("Монтажник без назначений");
            using var independentPhone = host.CreateClient();
            await ConnectAsync(office, independentPhone, unassigned);
            var independent = new FieldReportClient(independentPhone);
            var otherId = Guid.NewGuid();
            var otherDraft = await SendAsync(independent.CreateAsync(Draft(otherId, Guid.NewGuid(), Guid.NewGuid(),
                Guid.NewGuid(), Guid.NewGuid(), "day")), HttpStatusCode.Created);
            await SendAsync(independent.SubmitAsync(otherId, Version(otherDraft), Guid.NewGuid()), HttpStatusCode.OK);
            using var onlyAdmin = await sameDate.GetAsync($"{UnlistedOfficeEndpoints.Path}/{otherId}");
            Assert.Equal(HttpStatusCode.NotFound, onlyAdmin.StatusCode);
            Assert.Equal(id, FirstItem(await sameDate.GetFromJsonAsync<JsonElement>(UnlistedOfficeEndpoints.Path)).GetProperty("id").GetGuid());
            Assert.Equal(otherId, FirstItem(await independent.FeedAsync()).GetProperty("id").GetGuid());
            await SendAsync(administrator.GetAsync($"{UnlistedOfficeEndpoints.Path}/{otherId}"), HttpStatusCode.OK);
        }
    }

    private async Task<HttpClient> DeviceManagerAsync() => (await _world.Assignments.UserAsync("Устройства на всех стройках",
        WorkModule.DevicesManage, WorkModule.SitesAll, WorkModule.ReportReview)).Client;

    private object Draft(Guid id, Guid line, Guid custom, Guid photo, Guid changeId, string shift) => new
    {
        id, date = ReportWorld.Day16, shift, changeId, hours = 8, unlistedSiteName = "Подстанция на Седанке",
        lines = new object[]
        {
            new { id = line, workTypeId = _world.WorkType, unitId = _world.Unit, volume = 12m },
            new { id = custom, customName = "Обход трассы", unitId = _world.Unit, volume = 2m,
                photos = new[] { new { id = photo, originalName = "trace.jpg" } } },
        },
    };

    private static JsonElement FirstItem(JsonElement response) => Assert.Single(response.GetProperty("items").EnumerateArray());

    private static async Task<JsonElement> SendAsync(Task<HttpResponseMessage> request, HttpStatusCode status)
    {
        using var response = await request;
        return await ReadAsync(response, status);
    }
}
