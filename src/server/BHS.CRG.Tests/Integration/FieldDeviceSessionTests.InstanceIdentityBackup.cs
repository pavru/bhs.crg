using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using BHS.CRG.Api.Auth;
using BHS.CRG.Application.Activity;
using BHS.CRG.Application.Backup;
using BHS.CRG.Domain.Common;
using BHS.CRG.Infrastructure.Backup;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public sealed partial class FieldDeviceSessionTests
{
    private const string RestoreTarget = "instance_target";
    private const string LateWorkTarget = "instance_late_work";

    [Fact]
    public async Task Replacement_survives_import_of_earlier_full_backup_in_the_same_instance()
    {
        var (employee, manager, _) = await SetupAsync();
        using var office = manager;
        using var oldPhone = host.CreateClient();
        var original = await ConnectAsync(office, oldPhone, employee);
        using var rotation = await RefreshAsync(oldPhone, original.RefreshToken);
        var current = await CredentialsAsync(rotation);
        using var issued = await ReplaceAsync(office, original.DeviceId, await VersionAsync(office, employee), Guid.NewGuid());
        issued.EnsureSuccessStatusCode();
        var code = (await AssignmentWorld.JsonAsync(issued)).GetProperty("invitationCode").GetString()!;
        using var backupScope = host.Services.CreateScope();
        var backup = backupScope.ServiceProvider.GetRequiredService<BackupService>();
        await using var older = (await backup.ExportAsync(BackupScope.Full)).ZipStream;

        using var successorPhone = host.CreateClient();
        using var joined = await JoinAsync(successorPhone, code);
        var successor = await CredentialsAsync(joined);
        var imported = await backup.ImportAsync(older);
        Assert.True(imported.Success, string.Join('\n', imported.Warnings));

        Assert.False((await AuthenticateAsync(current.AccessToken)).Result.Succeeded);
        foreach (var token in new[] { original.RefreshToken, current.RefreshToken })
            await FieldReportClient.RefusedAsync(RefreshAsync(oldPhone, token), HttpStatusCode.Forbidden, "device-revoked");
        await FieldReportClient.RefusedAsync(JoinAsync(oldPhone, code), HttpStatusCode.Forbidden, "invitation-invalid");
        var access = await AuthenticateAsync(successor.AccessToken);
        Assert.True(access.Result.Succeeded);
        Assert.Equal(original.DeviceId, access.Access!.ReportScopeId);
        var devices = await office.GetFromJsonAsync<JsonElement>(DevicePath(employee));
        var source = Assert.Single(devices.EnumerateArray(), row => row.GetProperty("deviceId").GetGuid() == original.DeviceId);
        Assert.Equal(successor.DeviceId, source.GetProperty("replacedById").GetGuid());
    }

    [Fact]
    public async Task InstanceIdentity_import_while_work_is_disabled_cannot_activate_grants_on_later_start()
    {
        var (employee, manager, _) = await SetupAsync();
        using var office = manager;
        using var phone = host.CreateClient();
        var pending = await InviteAsync(office, employee);
        var initial = await ConnectAsync(office, phone, employee);
        using var rotation = await RefreshAsync(phone, initial.RefreshToken);
        var current = await CredentialsAsync(rotation);
        using var sourceScope = host.Services.CreateScope();
        var source = sourceScope.ServiceProvider.GetRequiredService<BackupService>();
        await using var full = (await source.ExportAsync(BackupScope.Full)).ZipStream;

        await using var targetClaim = new RestoreTargetClaim(LateWorkTarget);
        InstanceIdentityState forked;
        await using (var disabled = new InstanceIdentityWorkOffTargetHost())
        {
            await disabled.InitializeAsync();
            using var admin = await GrantedSignIn.WithPermissionsAsync(disabled, CorePermissions.SystemManage);
            using var scope = disabled.Services.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<BackupFileStore>();
            var before = (await admin.GetFromJsonAsync<InstanceIdentityState>("/api/settings/instance-identity"))!;
            var import = await RestoreArchiveAsync(admin, store, full);
            Assert.True(import.Success, string.Join('\n', import.Warnings));
            Assert.Contains(import.Warnings, warning => warning.Contains("«work»", StringComparison.Ordinal));
            Assert.Equal(before, await admin.GetFromJsonAsync<InstanceIdentityState>("/api/settings/instance-identity"));
            using var response = await ForkAsync(admin, before.Version);
            response.EnsureSuccessStatusCode();
            forked = (await response.Content.ReadFromJsonAsync<InstanceIdentityState>())!;
        }

        await using var reenabled = new InstanceIdentityReenabledTargetHost();
        await reenabled.InitializeAsync();
        using var target = reenabled.CreateClient();
        var info = await target.GetFromJsonAsync<JsonElement>("/api/field/info");
        Assert.Equal(forked.InstanceId, info.GetProperty("instanceId").GetGuid());
        await AssertForeignCredentialsAsync(target, pending, initial, current);
    }

    [Fact]
    public async Task InstanceIdentity_full_archive_import_and_continuation_keep_distinct_provenance()
    {
        var (employee, manager, _) = await SetupAsync();
        using var office = manager;
        using var phone = host.CreateClient();
        await _world.SiteAsync("Стройка источника");
        var pending = await InviteAsync(office, employee);
        var initial = await ConnectAsync(office, phone, employee);
        using var rotation = await RefreshAsync(phone, initial.RefreshToken);
        var current = await CredentialsAsync(rotation);
        using var sourceScope = host.Services.CreateScope();
        var source = sourceScope.ServiceProvider.GetRequiredService<BackupService>();
        await using var full = (await source.ExportAsync(BackupScope.Full)).ZipStream;
        await using var config = (await source.ExportAsync(BackupScope.Configuration)).ZipStream;
        await using var old = await RewriteFullAsync(full, (manifest) =>
        {
            manifest.Remove("instanceId");
            var work = manifest["ModuleData"]!.AsArray().Single(node => node!["Module"]!.GetValue<string>() == "work");
            foreach (var table in work!["Tables"]!.AsArray().Where(node =>
                         node!["Table"]!.GetValue<string>() is "device_sessions" or "device_invitations"))
                foreach (var row in table!["Rows"]!.AsArray())
                    row!.AsObject().Remove("InstanceId");
        });
        full.Position = 0;
        await using var corrupted = await RewriteFullAsync(full, manifest =>
        {
            var work = manifest["ModuleData"]!.AsArray().Single(node => node!["Module"]!.GetValue<string>() == "work");
            var sessions = work!["Tables"]!.AsArray().Single(node => node!["Table"]!.GetValue<string>() == "device_sessions");
            sessions!["Rows"]![0]!["InvitationId"] = Guid.NewGuid();
        });
        full.Position = 0;
        await using var incomplete = await RewriteFullAsync(full, manifest =>
        {
            manifest["OmittedModules"] = new JsonArray(JsonValue.Create("costs"));
        });
        full.Position = 0;
        await using var orphanedSection = await RewriteFullAsync(full, manifest =>
        {
            manifest["Sections"]!.AsArray().Add(JsonSerializer.SerializeToNode(new BackupSection(
                Guid.NewGuid(), Guid.NewGuid(), "Раздел без стройки", null, AssignmentHost.Now, AssignmentHost.Now)));
        });

        await using var targetClaim = new RestoreTargetClaim(RestoreTarget);
        await using var target = new InstanceIdentityWorkTargetHost();
        await target.InitializeAsync();
        var targetWorld = new AssignmentWorld(target);
        await targetWorld.ResetAsync();
        using var targetPhone = target.CreateClient();
        targetPhone.BaseAddress = new Uri("https://moved.example.test");
        using var targetScope = target.Services.CreateScope();
        var importing = targetScope.ServiceProvider.GetRequiredService<BackupService>();
        var identity = targetScope.ServiceProvider.GetRequiredService<InstanceIdentityStore>();
        var journal = targetScope.ServiceProvider.GetRequiredService<IActivityLog>();
        var before = await identity.ReadAsync(default);
        Assert.NotEqual(initial.InstanceId, before.InstanceId);

        var (_, systemManager) = await targetWorld.UserAsync("Администратор резервных копий", CorePermissions.SystemManage);
        using var admin = systemManager;
        using var restricted = await GrantedSignIn.WithPermissionsAsync(target, CorePermissions.EmployeesRead);
        var fileStore = targetScope.ServiceProvider.GetRequiredService<BackupFileStore>();
        full.Position = 0;
        var copied = await fileStore.AcceptUploadAsync(full, "mob071-full.zip", default);
        try
        {
            using var missingVersion = await RequestRestoreAsync(admin, copied.FileName, null);
            Assert.Equal(HttpStatusCode.BadRequest, missingVersion.StatusCode);
            using var staleVersion = await RequestRestoreAsync(admin, copied.FileName, before.Version - 1);
            Assert.Equal(HttpStatusCode.Conflict, staleVersion.StatusCode);
            using var blocked = await RequestRestoreAsync(targetPhone, copied.FileName, before.Version);
            Assert.Equal(HttpStatusCode.Unauthorized, blocked.StatusCode);
            using var denied = await RequestRestoreAsync(restricted, copied.FileName, before.Version);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        }
        finally
        {
            fileStore.Delete(copied.FileName);
        }

        await Assert.ThrowsAsync<ConflictException>(
            () => importing.ImportAsync(config, continueAtVersion: before.Version));
        await Assert.ThrowsAsync<ConflictException>(
            () => importing.ImportAsync(old, continueAtVersion: before.Version));
        await Assert.ThrowsAsync<ConflictException>(
            () => importing.ImportAsync(incomplete, continueAtVersion: before.Version));
        Assert.Equal(before, await identity.ReadAsync(default));
        var refused = await importing.ImportAsync(corrupted, continueAtVersion: before.Version);
        Assert.False(refused.Success);
        Assert.Equal(before, await identity.ReadAsync(default));
        Assert.Null(await journal.LastAsync(ActivityActions.InstanceContinued));
        Assert.False(await targetScope.ServiceProvider.GetRequiredService<AppDbContext>().Constructions.AnyAsync());

        var orphaned = await RestoreArchiveAsync(admin, fileStore, orphanedSection, before.Version);
        Assert.False(orphaned.Success);
        Assert.Contains(orphaned.Warnings, warning => warning.Contains("Не все записи полной копии", StringComparison.Ordinal));
        Assert.Equal(before, await identity.ReadAsync(default));
        Assert.Null(await journal.LastAsync(ActivityActions.InstanceContinued));
        Assert.False(await targetScope.ServiceProvider.GetRequiredService<AppDbContext>().Constructions.AnyAsync());

        config.Position = 0;
        var configuration = await RestoreArchiveAsync(admin, fileStore, config);
        Assert.True(configuration.Success, string.Join('\n', configuration.Warnings));
        Assert.Equal(before, await identity.ReadAsync(default));

        old.Position = 0;
        var oldReport = await RestoreArchiveAsync(admin, fileStore, old);
        Assert.True(oldReport.Success, string.Join('\n', oldReport.Warnings));
        Assert.Contains(oldReport.Warnings, warning => warning.Contains("UUID источника", StringComparison.Ordinal));
        await AssertForeignCredentialsAsync(targetPhone, pending, initial, current);
        var localProject = await targetWorld.SiteAsync("Стройка назначения");
        full.Position = 0;
        var ordinary = await importing.ImportAsync(full);
        Assert.True(ordinary.Success, string.Join('\n', ordinary.Warnings));
        Assert.True(await targetScope.ServiceProvider.GetRequiredService<AppDbContext>()
            .Constructions.AnyAsync(row => row.Id == localProject));
        Assert.Equal(before, await identity.ReadAsync(default));
        await AssertForeignCredentialsAsync(targetPhone, pending, initial, current);
        orphanedSection.Position = 0;
        var partial = await RestoreArchiveAsync(admin, fileStore, orphanedSection);
        Assert.True(partial.Success, string.Join('\n', partial.Warnings));
        Assert.Contains(partial.Warnings, warning => warning.Contains("их стройки нет", StringComparison.Ordinal));
        Assert.Equal(before, await identity.ReadAsync(default));
        full.Position = 0;
        await Assert.ThrowsAsync<ConflictException>(
            () => importing.ImportAsync(full, continueAtVersion: before.Version));
        Assert.Equal(before, await identity.ReadAsync(default));

        await targetWorld.ResetAsync();
        full.Position = 0;
        var continued = await RestoreArchiveAsync(admin, fileStore, full, before.Version);
        Assert.True(continued.Success, string.Join('\n', continued.Warnings));
        var after = await identity.ReadAsync(default);
        Assert.Equal(new InstanceIdentityState(initial.InstanceId, before.Version + 1), after);
        var continuation = (await journal.LastAsync(ActivityActions.InstanceContinued))!;
        Assert.Equal("Администратор резервных копий", continuation.ActorName);
        Assert.Equal(before.InstanceId.ToString(), continuation.Before);
        Assert.Equal(after.InstanceId.ToString(), continuation.After);
        full.Position = 0;
        var repeated = await importing.ImportAsync(full, continueAtVersion: after.Version);
        Assert.True(repeated.Success, string.Join('\n', repeated.Warnings));
        Assert.Equal(after, await identity.ReadAsync(default));
        Assert.Equal(continuation.Id, (await journal.LastAsync(ActivityActions.InstanceContinued))!.Id);
        using var joined = await JoinAsync(targetPhone, pending);
        Assert.Equal(after.InstanceId, (await CredentialsAsync(joined)).InstanceId);
        using var replay = await RefreshAsync(targetPhone, initial.RefreshToken);
        Assert.Equal(current, await CredentialsAsync(replay));
        using var refreshed = await RefreshAsync(targetPhone, current.RefreshToken);
        Assert.Equal(after.InstanceId, (await CredentialsAsync(refreshed)).InstanceId);
        using var stillSource = await RefreshAsync(phone, current.RefreshToken);
        Assert.Equal(initial.InstanceId, (await CredentialsAsync(stillSource)).InstanceId);
    }

    private static async Task<RestoreReport> RestoreArchiveAsync(
        HttpClient admin, BackupFileStore store, Stream archive, long? continuation = null)
    {
        var stored = await store.AcceptUploadAsync(archive, $"mob071-{Guid.NewGuid():N}.zip", default);
        try
        {
            using var response = continuation is null
                ? await admin.PostAsJsonAsync("/api/backup/restore", new { fileName = stored.FileName })
                : await RequestRestoreAsync(admin, stored.FileName, continuation);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<RestoreReport>())!;
        }
        finally
        {
            store.Delete(stored.FileName);
        }
    }

    private static async Task<HttpResponseMessage> RequestRestoreAsync(HttpClient client, string fileName, long? version)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/backup/restore")
        {
            Content = JsonContent.Create(new { fileName, identityMode = "continue-source" }),
        };
        if (version is { } seen)
            request.Headers.TryAddWithoutValidation("If-Match", seen.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return await client.SendAsync(request);
    }

    private static async Task AssertForeignCredentialsAsync(HttpClient phone, string invitation,
        Modules.Work.Devices.DeviceCredentials initial, Modules.Work.Devices.DeviceCredentials current)
    {
        using var join = await JoinAsync(phone, invitation);
        await ReasonAsync(join, HttpStatusCode.Forbidden, "invitation-invalid");
        using var previous = await RefreshAsync(phone, initial.RefreshToken);
        using var active = await RefreshAsync(phone, current.RefreshToken);
        await ReasonAsync(previous, HttpStatusCode.Unauthorized, "invalid-session");
        await ReasonAsync(active, HttpStatusCode.Unauthorized, "invalid-session");
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/field/v1/reports");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", current.AccessToken);
        using var access = await phone.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, access.StatusCode);
    }

    private static async Task<Stream> RewriteFullAsync(Stream source, Action<JsonObject> change)
    {
        var copy = new MemoryStream();
        using var original = new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: true);
        using (var newArchive = new ZipArchive(copy, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var entry in original.Entries)
            {
                await using var input = entry.Open();
                await using var output = newArchive.CreateEntry(entry.FullName).Open();
                if (entry.FullName != "manifest.json")
                {
                    await input.CopyToAsync(output);
                    continue;
                }
                var manifest = (await JsonNode.ParseAsync(input))!.AsObject();
                change(manifest);
                await JsonSerializer.SerializeAsync(output, manifest);
            }
        }
        copy.Position = 0;
        return copy;
    }

    private sealed class InstanceIdentityWorkTargetHost : AssignmentHost
    {
        protected override string DatabaseSuffix => RestoreTarget;
        protected override bool UseConnectionPooling => false;
        protected override IReadOnlyList<string> SchemasDroppedBeforeStart => ["work", "public"];
    }

    private sealed class InstanceIdentityWorkOffTargetHost : ModuleOnlyHost
    {
        protected override string ModuleCode => "id";
        protected override string DatabaseSuffix => LateWorkTarget;
        protected override bool UseConnectionPooling => false;
        protected override IReadOnlyList<string> SchemasDroppedBeforeStart => ["work", "public"];
    }

    private sealed class InstanceIdentityReenabledTargetHost : AssignmentHost
    {
        protected override string DatabaseSuffix => LateWorkTarget;
        protected override bool UseConnectionPooling => false;
    }

    private sealed class RestoreTargetClaim(string suffix) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => TestRunDatabase.ReleaseClaimAsync(TestDatabases.ConnectionString(suffix));
    }
}
