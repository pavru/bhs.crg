using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Modules.Work;
using BHS.CRG.Modules.Work.Devices;
using BHS.CRG.Modules.Work.Summary;

namespace BHS.CRG.Tests.Integration;

public sealed partial class FieldDeviceSessionTests
{
    [Fact]
    public async Task Office_keeps_each_phone_observation_and_summary_uses_latest_server_contact()
    {
        var (employee, officeClient, _) = await SetupAsync(scoped: true);
        using var office = officeClient;
        var (_, summaryClient) = await _world.UserAsync("Руководитель", WorkModule.ReportRead);
        using var summary = summaryClient;
        using var firstPhone = host.CreateClient();
        using var secondPhone = host.CreateClient();
        var first = await ConnectAsync(office, firstPhone, employee);
        var second = await ConnectAsync(office, secondPhone, employee);
        firstPhone.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", first.AccessToken);
        secondPhone.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", second.AccessToken);
        const string day = "2026-10-31";
        const string url = SummaryEndpoints.Path + "?from=" + day + "&to=" + day;
        var measuredAt = AssignmentHost.Now.AddHours(-1);

        var unknown = await ReadDevicesAsync(office, employee);
        Assert.Equal(2, unknown.Count);
        Assert.All(unknown.Values, row => Assert.Equal(JsonValueKind.Null, row.GetProperty("observation").ValueKind));

        await ObserveAsync(firstPhone, 2, measuredAt, day);
        var initial = (await ReadDevicesAsync(office, employee))[first.DeviceId].GetProperty("observation");
        Assert.Equal(2, initial.GetProperty("pendingReports").GetInt32());
        Assert.Equal(day, initial.GetProperty("oldestPendingDate").GetString());
        Assert.Equal(measuredAt, initial.GetProperty("observedAt").GetDateTimeOffset());
        Assert.Equal(AssignmentHost.Now, initial.GetProperty("receivedAt").GetDateTimeOffset());

        try
        {
            var secondContact = AssignmentHost.Now.AddMinutes(1);
            host.ModuleTime = secondContact;
            await ObserveAsync(secondPhone, 0, measuredAt.AddMinutes(5));
            var page = await summary.GetFromJsonAsync<JsonElement>(url);
            var row = Assert.Single(page.GetProperty("rows").EnumerateArray());
            Assert.Equal(secondContact, row.GetProperty("contact").GetProperty("lastContactAt").GetDateTimeOffset());

            var firstContact = secondContact.AddMinutes(1);
            host.ModuleTime = firstContact;
            await ObserveAsync(firstPhone, 0, measuredAt.AddMinutes(-5));
            var final = await ReadDevicesAsync(office, employee);
            var empty = final[first.DeviceId].GetProperty("observation");
            Assert.Equal(0, empty.GetProperty("pendingReports").GetInt32());
            Assert.Equal(JsonValueKind.Null, empty.GetProperty("oldestPendingDate").ValueKind);
            Assert.Equal(measuredAt.AddMinutes(-5), empty.GetProperty("observedAt").GetDateTimeOffset());
            Assert.Equal(firstContact, empty.GetProperty("receivedAt").GetDateTimeOffset());
            Assert.Equal(firstContact, empty.GetProperty("lastContactAt").GetDateTimeOffset());
            Assert.Equal(secondContact, final[second.DeviceId].GetProperty("observation").GetProperty("lastContactAt").GetDateTimeOffset());

            page = await summary.GetFromJsonAsync<JsonElement>(url);
            var contact = Assert.Single(page.GetProperty("rows").EnumerateArray()).GetProperty("contact");
            Assert.Equal("known", contact.GetProperty("state").GetString());
            Assert.Equal(firstContact, contact.GetProperty("lastContactAt").GetDateTimeOffset());
        }
        finally
        {
            host.ModuleTime = null;
        }
    }

    private static async Task<Dictionary<Guid, JsonElement>> ReadDevicesAsync(HttpClient office, Guid employee) =>
        (await office.GetFromJsonAsync<JsonElement>(DevicePath(employee))).EnumerateArray()
            .ToDictionary(row => row.GetProperty("deviceId").GetGuid());

    private static async Task ObserveAsync(HttpClient phone, int pendingReports, DateTimeOffset observedAt,
        string? oldestPendingDate = null)
    {
        using var response = await phone.PutAsJsonAsync("/api/field/v1" + FieldObservationEndpoints.Path,
            new { apkVersionCode = 23, pendingReports, oldestPendingDate, observedAt });
        response.EnsureSuccessStatusCode();
    }
}
