using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Modules.Work;
using BHS.CRG.Modules.Work.Data;
using BHS.CRG.Modules.Work.Devices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static BHS.CRG.Tests.Integration.AssignmentWorld;

namespace BHS.CRG.Tests.Integration;

public sealed partial class FieldDeviceSessionTests
{
    [Fact]
    public async Task Replacement_list_uses_one_invitation_per_device_and_returns_its_identity()
    {
        var (employee, manager, _) = await SetupAsync();
        using var office = manager;
        using var phone = host.CreateClient();
        var source = await ConnectAsync(office, phone, employee);
        var version = await VersionAsync(office, employee);
        try
        {
            host.ModuleTime = AssignmentHost.Now;
            using var first = await ReplaceAsync(office, source.DeviceId, version, Guid.NewGuid());
            first.EnsureSuccessStatusCode();
            var older = await JsonAsync(first);
            host.ModuleTime = AssignmentHost.Now.AddHours(25);
            using var second = await ReplaceAsync(office, source.DeviceId, version, Guid.NewGuid());
            second.EnsureSuccessStatusCode();
            var newer = await JsonAsync(second);
            Assert.NotEqual(older.GetProperty("invitationId").GetGuid(), newer.GetProperty("invitationId").GetGuid());

            // Два непогашенных выпуска при более раннем отсчёте времени не ломают чтение.
            host.ModuleTime = AssignmentHost.Now.AddHours(1);
            using var response = await office.GetAsync(DevicePath(employee));
            response.EnsureSuccessStatusCode();
            var row = Assert.Single((await JsonAsync(response)).EnumerateArray());
            Assert.Equal(newer.GetProperty("invitationId").GetGuid(), row.GetProperty("replacementInvitationId").GetGuid());
        }
        finally { host.ModuleTime = null; }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Replacement_uses_the_same_invitation_after_lost_response_and_has_only_one_successor(bool expired)
    {
        var (employee, manager, _) = await SetupAsync(scoped: true);
        using var office = manager;
        using var phone = host.CreateClient();
        var initial = await ConnectAsync(office, phone, employee);
        using var rotated = await RefreshAsync(phone, initial.RefreshToken);
        var current = await CredentialsAsync(rotated);
        if (expired)
        {
            using var scope = host.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<WorkDbContext>();
            await db.DeviceSessions.Where(s => s.Id == initial.DeviceId).ExecuteUpdateAsync(
                update => update.SetProperty(s => s.SessionExpiresAt, AssignmentHost.Now.AddMinutes(-1)));
        }
        else
        {
            using var revoked = await RevokeAsync(office, initial.DeviceId, await VersionAsync(office, employee), "lost");
            revoked.EnsureSuccessStatusCode();
            // В копии до MOB-08.1 новый признак отсутствует. Подтверждает основание существующий журнал.
            using var scope = host.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<WorkDbContext>().DeviceSessions
                .Where(s => s.Id == initial.DeviceId).ExecuteUpdateAsync(
                    update => update.SetProperty(s => s.ClosedByDismissal, (bool?)null));
        }

        phone.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", current.AccessToken);
        var denied = expired ? HttpStatusCode.Unauthorized : HttpStatusCode.Forbidden;
        var deniedReason = expired ? "invalid-session" : "device-revoked";
        await FieldReportClient.RefusedAsync(phone.GetAsync("/api/field/v1/reports"), denied, deniedReason);
        await FieldReportClient.RefusedAsync(RefreshAsync(phone, initial.RefreshToken), denied, deniedReason);

        var version = await VersionAsync(office, employee);
        var attempt = Guid.NewGuid();
        using var missing = await ReplaceAsync(office, initial.DeviceId, null, attempt);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        using var stale = await ReplaceAsync(office, initial.DeviceId, "0", attempt);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var (_, viewer) = await _world.UserAsync("Читатель", WorkModule.Assign, WorkModule.SitesAll);
        using var unprivileged = viewer;
        using var noPermission = await ReplaceAsync(unprivileged, initial.DeviceId, version, attempt);
        Assert.Equal(HttpStatusCode.Forbidden, noPermission.StatusCode);

        var otherAttempt = Guid.NewGuid();
        var results = await Task.WhenAll(ReplaceAsync(office, initial.DeviceId, version, attempt),
            ReplaceAsync(office, initial.DeviceId, version, otherAttempt));
        using var issued = Assert.Single(results, response => response.StatusCode == HttpStatusCode.OK);
        using var conflict = Assert.Single(results, response => response.StatusCode == HttpStatusCode.Conflict);
        var original = await JsonAsync(issued);
        var winningChange = ReferenceEquals(issued, results[0]) ? attempt : otherAttempt;
        using var repeat = await ReplaceAsync(office, initial.DeviceId, version, winningChange);
        repeat.EnsureSuccessStatusCode();
        Assert.True(JsonElement.DeepEquals(original, await JsonAsync(repeat)));
        using var changed = await ReplaceAsync(office, initial.DeviceId, version, winningChange, "https://another.example");
        Assert.Equal(HttpStatusCode.Conflict, changed.StatusCode);

        var code = original.GetProperty("invitationCode").GetString()!;
        using var successorPhone = host.CreateClient();
        var joins = await Task.WhenAll(JoinAsync(successorPhone, code), JoinAsync(successorPhone, code));
        using var accepted = Assert.Single(joins, response => response.StatusCode == HttpStatusCode.OK);
        using var rejected = Assert.Single(joins, response => response.StatusCode == HttpStatusCode.Forbidden);
        await ReasonAsync(rejected, HttpStatusCode.Forbidden, "invitation-invalid");
        var joined = await CredentialsAsync(accepted);
        Assert.Equal(initial.InstanceId, joined.InstanceId);
        Assert.Equal(initial.EmployeeId, joined.EmployeeId);
        Assert.NotEqual(initial.DeviceId, joined.DeviceId);
        await FieldReportClient.RefusedAsync(phone.GetAsync("/api/field/v1/reports"), HttpStatusCode.Forbidden, "device-revoked");
        foreach (var token in new[] { initial.RefreshToken, current.RefreshToken })
            await FieldReportClient.RefusedAsync(RefreshAsync(phone, token), HttpStatusCode.Forbidden, "device-revoked");

        using var devices = await office.GetAsync(DevicePath(employee));
        var rows = (await JsonAsync(devices)).EnumerateArray().ToArray();
        Assert.Equal(2, rows.Length);
        var old = Assert.Single(rows, row => row.GetProperty("deviceId").GetGuid() == initial.DeviceId);
        Assert.Equal(joined.DeviceId, old.GetProperty("replacedById").GetGuid());
        Assert.False(old.GetProperty("canReplace").GetBoolean());
        Assert.DoesNotContain(code, old.GetRawText(), StringComparison.Ordinal);
        using var consumed = await ReplaceAsync(office, initial.DeviceId, version, winningChange);
        Assert.Equal(HttpStatusCode.Conflict, consumed.StatusCode);

        using var journalScope = host.Services.CreateScope();
        var services = journalScope.ServiceProvider;
        var work = services.GetRequiredService<WorkDbContext>();
        // Запись аудита уже доставлена, но метка доставки потеряна.
        await work.DeviceInvitations.Where(i => i.ReplacesDeviceId == initial.DeviceId).ExecuteUpdateAsync(
            update => update.SetProperty(i => i.ReplacementJournaledAt, (DateTimeOffset?)null));
        await services.GetRequiredService<DeviceReplacementJournal>().DeliverPendingAsync(default);
        var core = services.GetRequiredService<AppDbContext>();
        var audit = await core.ActivityRecords.SingleAsync(row => row.Action == DeviceActions.Replaced.Code
            && row.TargetId == initial.DeviceId.ToString());
        Assert.Equal("Менеджер", audit.ActorName);
        Assert.Contains(joined.DeviceId.ToString(), audit.After, StringComparison.Ordinal);
        Assert.DoesNotContain(code, audit.After, StringComparison.Ordinal);

        var currentVersion = Assert.Single(rows, row => row.GetProperty("deviceId").GetGuid() == joined.DeviceId)
            .GetProperty("version").GetString();
        using var another = await ReplaceAsync(office, joined.DeviceId, currentVersion, Guid.NewGuid());
        another.EnsureSuccessStatusCode();
        using var nextPhone = host.CreateClient();
        using var nextJoin = await JoinAsync(nextPhone, (await JsonAsync(another)).GetProperty("invitationCode").GetString()!);
        var next = await CredentialsAsync(nextJoin);
        var scopeId = await work.DeviceSessions.AsNoTracking().Where(s => s.Id == next.DeviceId)
            .Select(s => s.ReportScopeId).SingleAsync();
        Assert.Equal(initial.DeviceId, scopeId);
    }

    [Fact]
    public async Task Loss_after_dismissal_does_not_restore_transfer_even_with_an_existing_invitation()
    {
        var (employee, manager, _) = await SetupAsync();
        using var office = manager;
        using var phone = host.CreateClient();
        var old = await ConnectAsync(office, phone, employee);
        var changeId = Guid.NewGuid();
        using var issued = await ReplaceAsync(office, old.DeviceId, await VersionAsync(office, employee), changeId);
        issued.EnsureSuccessStatusCode();
        var code = (await JsonAsync(issued)).GetProperty("invitationCode").GetString()!;
        using var dismissed = await RevokeAsync(office, old.DeviceId, await VersionAsync(office, employee), "dismissal");
        dismissed.EnsureSuccessStatusCode();
        using var lost = await RevokeAsync(office, old.DeviceId, await VersionAsync(office, employee), "lost");
        lost.EnsureSuccessStatusCode();
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<WorkDbContext>();
            Assert.True(await db.DeviceSessions.Where(s => s.Id == old.DeviceId).Select(s => s.ClosedByDismissal).SingleAsync());
            await db.DeviceSessions.Where(s => s.Id == old.DeviceId).ExecuteUpdateAsync(
                update => update.SetProperty(s => s.ClosedByDismissal, (bool?)null));
        }
        using var joined = await JoinAsync(phone, code);
        await ReasonAsync(joined, HttpStatusCode.Forbidden, "invitation-invalid");
        using var retry = await ReplaceAsync(office, old.DeviceId, await VersionAsync(office, employee), Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Conflict, retry.StatusCode);

        using var legacyPhone = host.CreateClient();
        var legacy = await ConnectAsync(office, legacyPhone, employee);
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<WorkDbContext>();
            await db.DeviceSessions.Where(s => s.Id == legacy.DeviceId).ExecuteUpdateAsync(update =>
                update.SetProperty(s => s.Revocation, DeviceRevocation.Lost)
                    .SetProperty(s => s.RevokedAt, AssignmentHost.Now));
        }
        using var devices = await office.GetAsync(DevicePath(employee));
        var row = Assert.Single((await JsonAsync(devices)).EnumerateArray(), value =>
            value.GetProperty("deviceId").GetGuid() == legacy.DeviceId);
        Assert.False(row.GetProperty("canReplace").GetBoolean());
        using var unknown = await ReplaceAsync(office, legacy.DeviceId, row.GetProperty("version").GetString(), Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Conflict, unknown.StatusCode);
    }

    internal static async Task<HttpResponseMessage> ReplaceAsync(HttpClient office, Guid device, string? version,
        Guid changeId, string url = "https://field.example.test")
    {
        using var request = Versioned(HttpMethod.Post, $"/api/work/devices/{device}/replacement-invitations", version,
            new { changeId, serverUrl = url, transport = "https-system" });
        return await office.SendAsync(request);
    }
}
