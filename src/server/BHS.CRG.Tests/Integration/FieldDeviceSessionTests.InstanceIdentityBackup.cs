using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using BHS.CRG.Api.Auth;
using BHS.CRG.Application.Backup;
using BHS.CRG.Domain.Common;
using BHS.CRG.Infrastructure.Backup;
using BHS.CRG.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public sealed partial class FieldDeviceSessionTests
{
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

        await using var target = new InstanceIdentityWorkTargetHost();
        await target.InitializeAsync();
        var targetWorld = new AssignmentWorld(target);
        await targetWorld.ResetAsync();
        using var targetPhone = target.CreateClient();
        using var targetScope = target.Services.CreateScope();
        var importing = targetScope.ServiceProvider.GetRequiredService<BackupService>();
        var identity = targetScope.ServiceProvider.GetRequiredService<InstanceIdentityStore>();
        var before = await identity.ReadAsync(default);
        Assert.NotEqual(initial.InstanceId, before.InstanceId);

        var (_, systemManager) = await targetWorld.UserAsync("Администратор резервных копий", CorePermissions.SystemManage);
        using var admin = systemManager;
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
        }
        finally
        {
            fileStore.Delete(copied.FileName);
        }

        await Assert.ThrowsAsync<ConflictException>(
            () => importing.ImportAsync(config, continueAtVersion: before.Version));
        await Assert.ThrowsAsync<ConflictException>(
            () => importing.ImportAsync(old, continueAtVersion: before.Version));
        Assert.Equal(before, await identity.ReadAsync(default));
        var refused = await importing.ImportAsync(corrupted, continueAtVersion: before.Version);
        Assert.False(refused.Success);
        Assert.Equal(before, await identity.ReadAsync(default));
        Assert.False(await targetScope.ServiceProvider.GetRequiredService<AppDbContext>().Constructions.AnyAsync());

        old.Position = 0;
        var oldReport = await RestoreArchiveAsync(admin, fileStore, old);
        Assert.True(oldReport.Success, string.Join('\n', oldReport.Warnings));
        Assert.Contains(oldReport.Warnings, warning => warning.Contains("UUID источника", StringComparison.Ordinal));
        await AssertForeignCredentialsAsync(targetPhone, pending, initial, current);
        full.Position = 0;
        var ordinary = await importing.ImportAsync(full);
        Assert.True(ordinary.Success, string.Join('\n', ordinary.Warnings));
        Assert.Equal(before, await identity.ReadAsync(default));
        await AssertForeignCredentialsAsync(targetPhone, pending, initial, current);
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
        full.Position = 0;
        var repeated = await importing.ImportAsync(full, continueAtVersion: after.Version);
        Assert.True(repeated.Success, string.Join('\n', repeated.Warnings));
        Assert.Equal(after, await identity.ReadAsync(default));
        using var joined = await JoinAsync(targetPhone, pending);
        Assert.Equal(after.InstanceId, (await CredentialsAsync(joined)).InstanceId);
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
        protected override string DatabaseSuffix => "instance_target";
        protected override IReadOnlyList<string> SchemasDroppedBeforeStart => ["work", "public"];
    }
}
