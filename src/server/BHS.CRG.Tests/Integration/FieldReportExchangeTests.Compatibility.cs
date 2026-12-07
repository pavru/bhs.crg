using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Modules.Work;
using static BHS.CRG.Tests.Integration.FieldReportClient;
using static BHS.CRG.Tests.Integration.ReviewWorld;

namespace BHS.CRG.Tests.Integration;

public sealed partial class FieldReportExchangeTests
{
    [Fact]
    public async Task Published_threshold_gates_writes_and_leaves_reads_observation_and_sessions_available()
    {
        await World.SeedAsync();
        using var office = await ManagerAsync();
        using var phone = host.CreateClient();
        const string reports = FieldReportClient.Path;
        var id = Guid.NewGuid();
        var line = Guid.NewGuid();
        host.FieldSenderMinimum = 2;
        try
        {
            var employee = await World.EmployeeAsync("Монтажник");
            var credentials = await ConnectAsync(office, phone, employee);
            var info = await phone.GetFromJsonAsync<JsonElement>("/api/field/info");
            Assert.Equal(2, info.GetProperty("minimumSenderVersionCode").GetInt32());
            var field = new FieldReportClient(phone);
            using var created = await field.CreateAsync(World.Draft(id, World.SiteA, lineId: line, changeId: Guid.NewGuid()), 2);
            var before = await ReadAsync(created, HttpStatusCode.Created);
            var next = World.Draft(Guid.NewGuid(), World.SiteA, changeId: Guid.NewGuid());
            var edit = World.Draft(id, World.SiteA, hours: 9, lineId: line, changeId: Guid.NewGuid());
            var submit = new { changeId = Guid.NewGuid(), deviceTime = Evening16 };
            foreach (var (method, path, version, body) in new (HttpMethod, string, string?, object)[]
            {
                (HttpMethod.Post, reports, null, next),
                (HttpMethod.Put, $"{reports}/{id}", Version(before), edit),
                (HttpMethod.Post, $"{reports}/{id}/submit", Version(before), submit),
                (HttpMethod.Post, AssignmentReports, null, next),
                (HttpMethod.Put, $"{AssignmentReports}/{id}", Version(before), edit),
            })
            {
                await RefusedAsync(SendAsync(method, path, version, body, "1"), HttpStatusCode.Conflict, "client-outdated");
                await RefusedAsync(SendAsync(method, path, version, body, null), HttpStatusCode.BadRequest, "invalid-request");
                await RefusedAsync(SendAsync(method, path, version, body, "3.4.0"), HttpStatusCode.BadRequest, "invalid-request");
            }

            var read = await phone.GetFromJsonAsync<JsonElement>($"{reports}/{id}");
            Assert.True(JsonElement.DeepEquals(before, read));
            Assert.Equal(1, await World.ReportCountAsync());
            foreach (var path in new[] { reports, $"{reports}/photo-limits", "/api/field/v1/references/classifier", AssignmentRead })
            {
                using var response = await SendAsync(HttpMethod.Get, path, null, null, "1");
                await ReadAsync(response, HttpStatusCode.OK);
            }
            using var observation = await SendAsync(HttpMethod.Put, "/api/field/v1/device/observation", null,
                new { apkVersionCode = 1, pendingReports = 0, observedAt = AssignmentHost.Now }, "1");
            await ReadAsync(observation, HttpStatusCode.OK);
            await RotateAsync(phone, credentials);
            await RefusedAsync(SendAsync(HttpMethod.Put, $"{reports}/{id}", "1", edit, "9000000"),
                HttpStatusCode.Conflict, "version-conflict");
            using var changed = await SendAsync(HttpMethod.Put, $"{reports}/{id}", Version(before), edit, "9000000");
            await ReadAsync(changed, HttpStatusCode.OK);
        }
        finally
        {
            host.FieldSenderMinimum = WorkModule.MinimumFieldSenderVersionCode;
        }

        async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? version, object? body,
            string? versionCode)
        {
            using var request = AssignmentWorld.Versioned(method, path, version, body);
            if (versionCode is not null) request.Headers.Add("X-Field-Version-Code", versionCode);
            return await phone.SendAsync(request);
        }
    }
}
