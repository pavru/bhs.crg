using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Modules.Work;
using BHS.CRG.Modules.Work.Data;
using BHS.CRG.Modules.Work.Devices;
using BHS.CRG.Modules.Work.Unlisted;
using BHS.CRG.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static BHS.CRG.Tests.Integration.FieldReportClient;
using static BHS.CRG.Tests.Integration.ReviewWorld;

namespace BHS.CRG.Tests.Integration;

public sealed partial class FieldDeviceProxyTests
{
    [FieldDeviceProxyFact]
    public async Task Replacement_through_external_nginx_restores_only_selected_unlisted_reports_and_binding_maps()
    {
        var review = new ReviewWorld(host);
        await review.SeedAsync();
        var world = review.Reports;
        var employee = await world.EmployeeAsync("Монтажник");
        var foreignEmployee = await world.EmployeeAsync("Другой монтажник");
        var (_, manager) = await world.Assignments.UserAsync("Менеджер", WorkModule.ReportReview, WorkModule.UnlistedRead,
            WorkModule.DevicesManage, WorkModule.SitesAll);
        using var office = manager;
        var start = new ProcessStartInfo("python") { RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add(RepoPaths.File("deploy", "field-proxy.tests.py"));
        start.ArgumentList.Add(office.BaseAddress!.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        start.ArgumentList.Add("--hold-stdin");
        using var proxy = Process.Start(start)!;
        var errors = proxy.StandardError.ReadToEndAsync();
        try
        {
            var address = await proxy.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(60));
            Assert.True(address is not null, await ErrorIfExitedAsync(proxy, errors));
            var uri = new Uri(address);
            using var siblingPhone = new HttpClient { BaseAddress = uri };
            await ConnectAsync(office, siblingPhone, employee);
            using var outsiderPhone = new HttpClient { BaseAddress = uri };
            await ConnectAsync(office, outsiderPhone, foreignEmployee);
            var sibling = new FieldReportClient(siblingPhone);
            var siblingId = Guid.NewGuid();
            await ReplaceReadAsync(sibling.CreateAsync(Report(siblingId, Guid.NewGuid(), Guid.NewGuid(), "2026-10-29")),
                HttpStatusCode.Created);

            foreach (var afterLoss in new[] { true, false })
            {
                using var oldPhone = new HttpClient { BaseAddress = uri };
                var initial = await ConnectAsync(office, oldPhone, employee);
                var old = await RotateAsync(oldPhone, initial);
                var client = new FieldReportClient(oldPhone);
                var id = Guid.NewGuid();
                var line = Guid.NewGuid();
                var photo = Guid.NewGuid();
                var day = afterLoss ? "2026-10-30" : "2026-10-31";
                var regular = Guid.NewGuid();
                var target = await ReplaceReadAsync(client.CreateAsync(Report(regular, line, photo, day, world.SiteA)),
                    HttpStatusCode.Created);
                target = await ReplaceReadAsync(client.SubmitAsync(regular, Version(target), Guid.NewGuid()), HttpStatusCode.OK);
                var request = Report(id, line, photo, day);
                using var lostWriteResponse = await client.CreateAsync(request);
                Assert.Equal(HttpStatusCode.Created, lostWriteResponse.StatusCode);
                var saved = await ReplaceReadAsync(client.GetAsync(id), HttpStatusCode.OK);
                var submitId = Guid.NewGuid();
                var submitted = await ReplaceReadAsync(client.SubmitAsync(id, Version(saved), submitId), HttpStatusCode.OK);

                if (afterLoss)
                    await RevokeAsync(office, old, "lost");
                else
                {
                    using var scope = host.Services.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<WorkDbContext>();
                    await db.DeviceSessions.Where(s => s.Id == old.DeviceId).ExecuteUpdateAsync(update =>
                        update.SetProperty(s => s.SessionExpiresAt, AssignmentHost.Now.AddMinutes(-1)));
                }

                var before = afterLoss ? HttpStatusCode.Forbidden : HttpStatusCode.Unauthorized;
                var reason = afterLoss ? "device-revoked" : "invalid-session";
                await RefusedAsync(client.GetAsync(id), before, reason);
                foreach (var oldToken in new[] { initial.RefreshToken, old.RefreshToken })
                    await RefusedAsync(RefreshAsync(oldPhone, oldToken), before, reason);

                var officeDevices = await office.GetFromJsonAsync<JsonElement>($"/api/work/devices/employees/{employee}");
                var version = Version(Assert.Single(officeDevices.EnumerateArray(),
                    row => row.GetProperty("deviceId").GetGuid() == old.DeviceId));
                var invitation = await ReplaceReadAsync(FieldDeviceSessionTests.ReplaceAsync(
                    office, old.DeviceId, version, Guid.NewGuid()), HttpStatusCode.OK);
                var invitationCode = invitation.GetProperty("invitationCode").GetString();
                var bindRequest = new { constructionId = world.SiteA, changeId = Guid.NewGuid(), targetId = regular,
                    targetVersion = Version(target) };
                if (afterLoss) await BindAsync();

                using var nextPhone = new HttpClient { BaseAddress = uri };
                using var joined = await nextPhone.PostAsJsonAsync("/api/field/join", new { invitationCode });
                var credential = await ReadAsync(joined, HttpStatusCode.OK);
                nextPhone.DefaultRequestHeaders.Authorization =
                    new AuthenticationHeaderValue("Bearer", credential.GetProperty("accessToken").GetString());
                var next = new FieldReportClient(nextPhone);
                await RefusedAsync(nextPhone.PostAsJsonAsync("/api/field/join", new { invitationCode }),
                    HttpStatusCode.Forbidden, "invitation-invalid");

                if (!afterLoss)
                {
                    var replay = await ReplaceReadAsync(next.CreateAsync(request), HttpStatusCode.OK);
                    Assert.Equal(id, replay.GetProperty("id").GetGuid());
                    Assert.True(replay.GetProperty("replayed").GetBoolean());
                    await BindAsync();
                }
                var aliased = await ReplaceReadAsync(next.GetAsync(id), HttpStatusCode.OK);
                Assert.Equal(regular, aliased.GetProperty("id").GetGuid());
                var mapping = aliased.GetProperty("binding");
                var repeatedCreate = await ReplaceReadAsync(next.CreateAsync(request), HttpStatusCode.OK);
                Assert.True(repeatedCreate.GetProperty("replayed").GetBoolean());
                Assert.True(JsonElement.DeepEquals(mapping, repeatedCreate.GetProperty("binding")));
                Assert.NotEqual(line, mapping.GetProperty("lines")[0].GetProperty("targetId").GetGuid());
                Assert.NotEqual(photo, mapping.GetProperty("photos")[0].GetProperty("targetId").GetGuid());
                var replayed = await ReplaceReadAsync(next.SubmitAsync(id, Version(saved), submitId), HttpStatusCode.OK);
                Assert.True(replayed.GetProperty("replayed").GetBoolean());
                Assert.True(JsonElement.DeepEquals(mapping, replayed.GetProperty("binding")));
                var feed = await next.FeedAsync();
                var fromFeed = Assert.Single(feed.GetProperty("items").EnumerateArray(),
                    item => item.GetProperty("id").GetGuid() == id);
                Assert.Equal(regular, fromFeed.GetProperty("binding").GetProperty("reportId").GetGuid());

                await RefusedAsync(sibling.GetAsync(id), HttpStatusCode.NotFound, "report-not-found");
                await RefusedAsync(new FieldReportClient(outsiderPhone).GetAsync(id), HttpStatusCode.NotFound, "report-not-found");
                await RefusedAsync(next.GetAsync(siblingId), HttpStatusCode.NotFound, "report-not-found");
                await RefusedAsync(client.GetAsync(id), HttpStatusCode.Forbidden, "device-revoked");
                foreach (var token in new[] { initial.RefreshToken, old.RefreshToken })
                    await RefusedAsync(RefreshAsync(oldPhone, token), HttpStatusCode.Forbidden, "device-revoked");
                using var officeOnly = await nextPhone.GetAsync($"/api/work/devices/employees/{employee}");
                Assert.Equal(HttpStatusCode.NotFound, officeOnly.StatusCode);

                async Task BindAsync()
                {
                    using var command = AssignmentWorld.Versioned(HttpMethod.Post, $"{UnlistedOfficeEndpoints.Path}/{id}/bind",
                        Version(submitted), bindRequest);
                    await ReplaceReadAsync(office.SendAsync(command), HttpStatusCode.OK);
                }
            }

            using var dismissedPhone = new HttpClient { BaseAddress = uri };
            var dismissed = await ConnectAsync(office, dismissedPhone, employee);
            var list = await office.GetFromJsonAsync<JsonElement>($"/api/work/devices/employees/{employee}");
            var dismissedVersion = Version(Assert.Single(list.EnumerateArray(),
                row => row.GetProperty("deviceId").GetGuid() == dismissed.DeviceId));
            var pending = await ReplaceReadAsync(FieldDeviceSessionTests.ReplaceAsync(
                office, dismissed.DeviceId, dismissedVersion, Guid.NewGuid()), HttpStatusCode.OK);
            await RevokeAsync(office, dismissed, "dismissal");
            await RefusedAsync(dismissedPhone.PostAsJsonAsync("/api/field/join", new
            {
                invitationCode = pending.GetProperty("invitationCode").GetString(),
            }), HttpStatusCode.Forbidden, "invitation-invalid");

            using var racingPhone = new HttpClient { BaseAddress = uri };
            var racing = await ConnectAsync(office, racingPhone, employee);
            list = await office.GetFromJsonAsync<JsonElement>($"/api/work/devices/employees/{employee}");
            var racingVersion = Version(Assert.Single(list.EnumerateArray(),
                row => row.GetProperty("deviceId").GetGuid() == racing.DeviceId));
            var racingInvitation = await ReplaceReadAsync(FieldDeviceSessionTests.ReplaceAsync(
                office, racing.DeviceId, racingVersion, Guid.NewGuid()), HttpStatusCode.OK);
            using var racingSuccessor = new HttpClient { BaseAddress = uri };
            var racingId = Guid.NewGuid();
            var oldClient = new FieldReportClient(racingPhone);
            var exchange = await Task.WhenAll(
                oldClient.CreateAsync(Report(racingId, Guid.NewGuid(), Guid.NewGuid(), "2026-10-28")),
                racingSuccessor.PostAsJsonAsync("/api/field/join", new
                {
                    invitationCode = racingInvitation.GetProperty("invitationCode").GetString(),
                }));
            using var wrote = exchange[0];
            Assert.Contains(wrote.StatusCode, new[] { HttpStatusCode.Created, HttpStatusCode.Forbidden });
            using var moved = exchange[1];
            var successor = await ReadAsync(moved, HttpStatusCode.OK);
            racingSuccessor.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", successor.GetProperty("accessToken").GetString());
            using var recovered = await new FieldReportClient(racingSuccessor).GetAsync(racingId);
            Assert.Equal(wrote.StatusCode == HttpStatusCode.Created ? HttpStatusCode.OK : HttpStatusCode.NotFound,
                recovered.StatusCode);
            await RefusedAsync(oldClient.GetAsync(racingId), HttpStatusCode.Forbidden, "device-revoked");
        }
        finally
        {
            proxy.StandardInput.Close();
            await proxy.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        }

        object Report(Guid id, Guid line, Guid photo, string date, Guid? site = null) => new
        {
            id, date, changeId = Guid.NewGuid(), shift = "day", hours = 8, constructionId = site,
            unlistedSiteName = site is null ? "Подстанция" : null,
            lines = new[] { new { id = line, workTypeId = world.WorkType, unitId = world.Unit, volume = 2,
                photos = new[] { new { id = photo } } } },
        };
    }

    private static async Task<JsonElement> ReplaceReadAsync(Task<HttpResponseMessage> response, HttpStatusCode status)
    {
        using var result = await response;
        return await ReadAsync(result, status);
    }
}
