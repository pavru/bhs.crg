using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Application.Settings;
using BHS.CRG.Modules.Work;
using BHS.CRG.Modules.Work.Data;
using BHS.CRG.Modules.Work.Endpoints;
using BHS.CRG.Modules.Work.Unlisted;
using BHS.CRG.Tests.Work;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using static BHS.CRG.Tests.Integration.FieldReportClient;
using static BHS.CRG.Tests.Integration.ReviewWorld;

namespace BHS.CRG.Tests.Integration;

[Collection(AssignmentHost.Collection)]
public sealed class UnlistedReportDeliveryTests(AssignmentHost host)
{
    private readonly ReportWorld _world = new(host);

    [Fact]
    public async Task Replacement_migration_preserves_disjoint_scopes_and_existing_report_operations()
    {
        await _world.SeedAsync();
        var employee = await _world.EmployeeAsync("Монтажник");
        using var office = await DeviceManagerAsync();
        using var firstPhone = host.CreateClient();
        using var secondPhone = host.CreateClient();
        var source = await ConnectAsync(office, firstPhone, employee);
        await ConnectAsync(office, secondPhone, employee);
        var first = new FieldReportClient(firstPhone);
        var second = new FieldReportClient(secondPhone);
        var firstReport = Guid.NewGuid();
        var secondReport = Guid.NewGuid();
        var input = Draft(firstReport, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "day");
        var created = await SendAsync(first.CreateAsync(input), HttpStatusCode.Created);
        await SendAsync(second.CreateAsync(Draft(secondReport, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "day")),
            HttpStatusCode.Created);

        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<WorkDbContext>();
            var previous = db.Database.GetMigrations().Single(name => name.EndsWith("_DeviceInstanceIdentity", StringComparison.Ordinal));
            await db.GetService<IMigrator>().MigrateAsync(previous);
            await db.Database.MigrateAsync();
        }

        var retry = await SendAsync(first.CreateAsync(input), HttpStatusCode.OK);
        Assert.True(retry.GetProperty("replayed").GetBoolean());
        Assert.Equal(Version(created), Version(retry));
        await RefusedAsync(first.GetAsync(secondReport), HttpStatusCode.NotFound, "report-not-found");
        await RefusedAsync(second.GetAsync(firstReport), HttpStatusCode.NotFound, "report-not-found");

        var devices = await office.GetFromJsonAsync<JsonElement>($"/api/work/devices/employees/{employee}");
        var version = Version(Assert.Single(devices.EnumerateArray(),
            device => device.GetProperty("deviceId").GetGuid() == source.DeviceId));
        var invitation = await SendAsync(FieldDeviceSessionTests.ReplaceAsync(office, source.DeviceId, version, Guid.NewGuid()), HttpStatusCode.OK);
        using var nextPhone = host.CreateClient();
        var joined = await SendAsync(nextPhone.PostAsJsonAsync("/api/field/join", new
        {
            invitationCode = invitation.GetProperty("invitationCode").GetString(),
        }), HttpStatusCode.OK);
        nextPhone.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", joined.GetProperty("accessToken").GetString());
        var next = new FieldReportClient(nextPhone);
        Assert.Equal(Version(created), Version(await SendAsync(next.GetAsync(firstReport), HttpStatusCode.OK)));
        await RefusedAsync(next.GetAsync(secondReport), HttpStatusCode.NotFound, "report-not-found");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Report_id_is_reserved_across_field_and_web_creation(bool unlistedFirst)
    {
        await _world.SeedAsync();
        var (employee, installer) = await _world.InstallerAsync("Монтажник");
        using var web = installer;
        using var office = await DeviceManagerAsync();
        using var phone = host.CreateClient();
        await ConnectAsync(office, phone, employee);
        var client = new FieldReportClient(phone);
        var id = Guid.NewGuid();
        var unlisted = Draft(id, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "day");
        var ordinary = _world.Draft(id, _world.SiteA, changeId: Guid.NewGuid());

        if (unlistedFirst)
        {
            await SendAsync(client.CreateAsync(unlisted), HttpStatusCode.Created);
            await RefusedAsync(client.CreateAsync(ordinary), HttpStatusCode.Conflict, "report-conflict");
            using var conflict = await web.PostAsJsonAsync(ReportEndpoints.Path, ordinary);
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        }
        else
        {
            await SendAsync(web.PostAsJsonAsync(ReportEndpoints.Path, ordinary), HttpStatusCode.Created);
            await RefusedAsync(client.CreateAsync(unlisted), HttpStatusCode.Conflict, "report-conflict");
        }

        var item = FirstItem(await client.FeedAsync());
        Assert.Equal(id, item.GetProperty("id").GetGuid());
        Assert.Equal(unlistedFirst, item.GetProperty("constructionId").ValueKind == JsonValueKind.Null);
    }

    [Fact]
    public async Task Concurrent_creations_of_different_kinds_and_employees_share_the_id_lock()
    {
        await _world.SeedAsync();
        var ordinaryEmployee = await _world.EmployeeAsync("Монтажник на стройке");
        var unlistedEmployee = await _world.EmployeeAsync("Монтажник без стройки");
        using var office = await DeviceManagerAsync();
        using var ordinaryPhone = host.CreateClient();
        using var unlistedPhone = host.CreateClient();
        await ConnectAsync(office, ordinaryPhone, ordinaryEmployee);
        await ConnectAsync(office, unlistedPhone, unlistedEmployee);
        var ordinary = new FieldReportClient(ordinaryPhone);
        var unlisted = new FieldReportClient(unlistedPhone);
        var id = Guid.NewGuid();
        var responses = await Task.WhenAll(ordinary.CreateAsync(_world.Draft(id, _world.SiteA, changeId: Guid.NewGuid())),
            unlisted.CreateAsync(Draft(id, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "day")));
        using var first = responses[0];
        using var second = responses[1];
        Assert.Equal(new[] { HttpStatusCode.Created, HttpStatusCode.Conflict }, responses.Select(r => r.StatusCode).Order());
        var normalItems = (await ordinary.FeedAsync()).GetProperty("items").EnumerateArray();
        var unlistedItems = (await unlisted.FeedAsync()).GetProperty("items").EnumerateArray();
        Assert.Equal(id, Assert.Single(normalItems.Concat(unlistedItems)).GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task Photo_limit_is_checked_on_create_edit_and_submit_after_the_limit_changes()
    {
        await _world.SeedAsync();
        var employee = await _world.EmployeeAsync("Монтажник");
        using var office = await DeviceManagerAsync();
        using var phone = host.CreateClient();
        await ConnectAsync(office, phone, employee);
        var client = new FieldReportClient(phone);
        using var scope = host.Services.CreateScope();
        var settings = scope.ServiceProvider.GetRequiredService<IAppSettingsStore>();
        var id = Guid.NewGuid();
        var lineId = Guid.NewGuid();
        var photos = new[] { new { id = Guid.NewGuid() }, new { id = Guid.NewGuid() }, new { id = Guid.NewGuid() } };
        object Input(int count) => new
        {
            id, date = ReportWorld.Day16, shift = "day", changeId = Guid.NewGuid(), hours = 8, unlistedSiteName = "Новый объект",
            lines = new[] { new { id = lineId, workTypeId = _world.WorkType, unitId = _world.Unit, volume = 1m, photos = photos.Take(count) } },
        };

        await settings.SetAsync(WorkSettings.PhotosPerLine.Key, "2");
        await RefusedAsync(client.CreateAsync(Input(3)), HttpStatusCode.BadRequest, "invalid-request");
        await RefusedAsync(client.GetAsync(id), HttpStatusCode.NotFound, "report-not-found");
        var draft = await SendAsync(client.CreateAsync(Input(2)), HttpStatusCode.Created);
        await RefusedAsync(client.ChangeAsync(id, Version(draft), Input(3)), HttpStatusCode.BadRequest, "invalid-request");
        await settings.SetAsync(WorkSettings.PhotosPerLine.Key, "1");
        var submission = Guid.NewGuid();
        await RefusedAsync(client.SubmitAsync(id, Version(draft), submission), HttpStatusCode.BadRequest, "invalid-request");
        var unchanged = await SendAsync(client.GetAsync(id), HttpStatusCode.OK);
        Assert.Equal(Version(draft), Version(unchanged));
        Assert.Equal("draft", unchanged.GetProperty("status").GetString());
        Assert.Equal(2, unchanged.GetProperty("lines")[0].GetProperty("photos").GetArrayLength());
        var repaired = await SendAsync(client.ChangeAsync(id, Version(draft), Input(1)), HttpStatusCode.OK);
        var submitted = await SendAsync(client.SubmitAsync(id, Version(repaired), submission), HttpStatusCode.OK);
        Assert.Equal("submitted", submitted.GetProperty("status").GetString());
        Assert.Equal(photos[0].id, Assert.Single(submitted.GetProperty("lines")[0].GetProperty("photos").EnumerateArray())
            .GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task Night_without_site_keeps_company_window_and_original_identifiers_on_replay()
    {
        await _world.SeedAsync();
        var example = Assert.Single(SubmissionCasesTests.Cases(),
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
