using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Application.Backup;
using BHS.CRG.Domain.Common;
using BHS.CRG.Domain.Jobs;
using BHS.CRG.Infrastructure.Onec;
using BHS.CRG.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace BHS.CRG.Tests.Integration;

public partial class BackupServiceTests
{
    [Fact]
    public async Task BackupManifest_OnecNomenclature_FullRoundTripRestoresOnlyPublishedState()
    {
        var source = Guid.NewGuid();
        var options = fixture.Services.GetRequiredService<OnecODataOptions>();
        var previousOptions = (options.SourceId, options.BaseUrl, options.AllowedAddresses, options.Username,
            options.Password, options.AllowLocalHttp);
        try
        {
            options.SourceId = source;
            options.BaseUrl = "https://onec-backup-test.invalid/odata/standard.odata/";
            options.AllowedAddresses = ["192.0.2.1"];
            options.Username = "backup-test-user";
            options.Password = "backup-test-password";
            options.AllowLocalHttp = false;
            _ = fixture.Services.GetRequiredService<OnecSourceResolver>().Resolve(source, "unf");
            await AssertOnecFullRoundTripAsync(source);
        }
        finally
        {
            (options.SourceId, options.BaseUrl, options.AllowedAddresses, options.Username,
                options.Password, options.AllowLocalHttp) = previousOptions;
        }
    }

    private async Task AssertOnecFullRoundTripAsync(Guid source)
    {
        // Запущенную попытку в этом сценарии держит исполнитель. Без его замка фоновое
        // восстановление успевает перевести синтетическую попытку в терминальное состояние.
        var connection = new NpgsqlConnectionStringBuilder(IntegrationTestFixture.TestConnectionString) { Pooling = false };
        await using var lease = new NpgsqlConnection(connection.ConnectionString);
        await lease.OpenAsync();
        await using var take = new NpgsqlCommand("SELECT pg_advisory_lock(@key)", lease);
        take.Parameters.AddWithValue("key", AdvisoryLockKeys.OnecNomenclatureRefresh);
        await take.ExecuteNonQueryAsync();

        var emptySource = Guid.NewGuid();
        var current = Guid.NewGuid();
        var empty = Guid.NewGuid();
        var previous = Guid.NewGuid();
        var units = Guid.NewGuid();
        var projects = Guid.NewGuid();
        var unusedUnit = Guid.NewGuid();
        var project = Guid.NewGuid();
        var success = Guid.NewGuid();
        var failed = Guid.NewGuid();
        var partial = Guid.NewGuid();
        var failedProjects = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var version = Guid.NewGuid();
        var node = Guid.NewGuid();
        var workType = Guid.NewGuid();
        var unsupported = Guid.NewGuid();
        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.OnecSources.AddRange(
                new OnecSource { Id = source, Profile = "unf", CurrentGenerationId = current,
                    WorkTypesGenerationId = current, UnitsGenerationId = units, ProjectsGenerationId = projects },
                new OnecSource { Id = emptySource, Profile = "unf", CurrentGenerationId = empty });
            db.OnecGenerations.AddRange(
                new OnecGeneration { Id = current, SourceId = source, PublishedAt = now, Kind = OnecSnapshotKind.Nomenclature,
                    PublishedScope = OnecSnapshotScope.Stock | OnecSnapshotScope.WorkTypes },
                new OnecGeneration { Id = units, SourceId = source, PublishedAt = now, Kind = OnecSnapshotKind.Units,
                    PublishedScope = OnecSnapshotScope.Units },
                new OnecGeneration { Id = projects, SourceId = source, PublishedAt = now, Kind = OnecSnapshotKind.Projects,
                    PublishedScope = OnecSnapshotScope.Projects },
                new OnecGeneration { Id = previous, SourceId = source, PublishedAt = now.AddDays(-1) },
                new OnecGeneration { Id = empty, SourceId = emptySource, PublishedAt = now });
            db.OnecNodes.AddRange(
                new OnecNode { GenerationId = current, Kind = OnecEntityKind.Nomenclature, RefKey = node, DeletionMark = true,
                    ItemType = "Запас", VisibleIn = OnecSnapshotScope.Stock },
                new OnecNode { GenerationId = current, Kind = OnecEntityKind.Nomenclature, RefKey = workType,
                    ItemType = "ВидРабот", VisibleIn = OnecSnapshotScope.WorkTypes },
                new OnecNode { GenerationId = current, Kind = OnecEntityKind.Nomenclature, RefKey = unsupported,
                    ItemType = "Работа" },
                new OnecNode { GenerationId = units, Kind = OnecEntityKind.Unit, RefKey = unusedUnit, FullDescription = "" },
                new OnecNode { GenerationId = projects, Kind = OnecEntityKind.Project, RefKey = project },
                new OnecNode { GenerationId = previous, Kind = OnecEntityKind.Nomenclature, RefKey = node, Description = "Previous node" });
            db.OnecAttempts.AddRange(
                new OnecAttempt { Id = success, SourceId = source, SettingsVersion = version, CreatedAt = now,
                    FinishedAt = now, Status = OnecAttemptStatus.Succeeded, NomenclatureCount = 1 },
                new OnecAttempt { Id = failed, SourceId = source, SettingsVersion = version, CreatedAt = now.AddMinutes(1),
                    FinishedAt = now.AddMinutes(1), Status = OnecAttemptStatus.Failed, ErrorCode = "source-access-denied",
                    Scope = OnecSnapshotScope.Stock | OnecSnapshotScope.Units, RevokedScope = OnecSnapshotScope.Units },
                new OnecAttempt { Id = partial, SourceId = source, SettingsVersion = version, CreatedAt = now.AddMinutes(2),
                    FinishedAt = now.AddMinutes(2), Status = OnecAttemptStatus.Failed, ErrorCode = "direction-failed",
                    Scope = OnecSnapshotScope.Stock | OnecSnapshotScope.Projects, NomenclatureCount = 1,
                    ProjectsError = "invalid-source-tree" },
                new OnecAttempt { Id = failedProjects, SourceId = source, SettingsVersion = version, CreatedAt = now.AddMinutes(3),
                    FinishedAt = now.AddMinutes(3), Status = OnecAttemptStatus.Failed, ErrorCode = "source-timeout",
                    Scope = OnecSnapshotScope.Projects, ProjectsError = "source-timeout" },
                new OnecAttempt { Id = Guid.NewGuid(), JobId = Guid.NewGuid(), SourceId = source,
                    SettingsVersion = version, CreatedAt = now.AddMinutes(4), Status = OnecAttemptStatus.Running });
            await db.SaveChangesAsync();
            var setting = await db.OnecSettings.SingleAsync();
            setting.SourceId = source;
            setting.Profile = "unf";
            setting.Enabled = true;
            setting.Fingerprint = "private-route-fingerprint";
            setting.Version = version;
            setting.Managed = true;
            setting.BaseUrl = "https://managed-backup-test.invalid/odata/standard.odata/";
            setting.Username = "managed-backup-test-user";
            setting.ProtectedPassword = scope.ServiceProvider.GetRequiredService<OnecPasswordProtector>()
                .Protect("managed-backup-test-password");
            await db.SaveChangesAsync();
        }

        var config = await ExportTestManifestAsync(BackupScope.Configuration);
        Assert.False(config.TryGetProperty(nameof(BackupManifest.OnecNomenclature), out _));
        var full = await ExportTestManifestAsync(BackupScope.Full);
        var section = full.GetProperty(nameof(BackupManifest.OnecNomenclature));
        var archivedSource = section.GetProperty(nameof(BackupOnecNomenclature.Sources)).EnumerateArray()
            .Single(row => row.GetProperty(nameof(BackupOnecSource.Id)).GetGuid() == source);
        var legacyNodes = archivedSource.GetProperty(nameof(BackupOnecSource.Current))
            .GetProperty(nameof(BackupOnecGeneration.Nodes)).EnumerateArray();
        Assert.Equal(node, Assert.Single(legacyNodes).GetProperty(nameof(BackupOnecNode.RefKey)).GetGuid());
        Assert.DoesNotContain("backup-test-user", full.GetRawText());
        Assert.DoesNotContain("backup-test-password", full.GetRawText());
        Assert.DoesNotContain("onec-backup-test.invalid", full.GetRawText());
        Assert.DoesNotContain("private-route-fingerprint", section.GetRawText());
        Assert.DoesNotContain("managed-backup-test", full.GetRawText());
        using (var read = fixture.Services.CreateScope())
        {
            var stored = read.ServiceProvider.GetRequiredService<AppDbContext>();
            var ciphertext = await stored.OnecSettings.Select(s => s.ProtectedPassword).SingleAsync();
            Assert.NotNull(ciphertext);
            Assert.DoesNotContain(ciphertext!, full.GetRawText());
        }
        Assert.DoesNotContain(previous.ToString(), section.GetRawText());
        Assert.DoesNotContain("JobId", section.GetRawText());
        var legacyAttempts = section.GetProperty(nameof(BackupOnecNomenclature.Attempts)).EnumerateArray().ToArray();
        Assert.Equal([success, failed, partial], legacyAttempts.Select(row => row.GetProperty(nameof(BackupOnecAttempt.Id)).GetGuid()));
        Assert.Equal("source-access-denied", legacyAttempts[1].GetProperty(nameof(BackupOnecAttempt.ErrorCode)).GetString());
        Assert.Equal(nameof(OnecAttemptStatus.Succeeded), legacyAttempts[2].GetProperty(nameof(BackupOnecAttempt.Status)).GetString());
        Assert.Null(legacyAttempts[2].GetProperty(nameof(BackupOnecAttempt.ErrorCode)).GetString());
        Assert.Equal(4, section.GetProperty(nameof(BackupOnecNomenclature.DirectionalAttempts)).GetArrayLength());
        await lease.CloseAsync();

        var report = await ImportManifestZipAsync(full.Deserialize<BackupManifest>()!);
        Assert.True(report.Success, string.Join("\n", report.Warnings));

        using var restored = fixture.Services.CreateScope();
        var target = restored.ServiceProvider.GetRequiredService<AppDbContext>();
        var restoredSetting = await target.OnecSettings.SingleAsync();
        Assert.Equal(source, restoredSetting.SourceId);
        Assert.Equal("unf", restoredSetting.Profile);
        Assert.False(restoredSetting.Enabled);
        Assert.NotEqual(version, restoredSetting.Version);
        Assert.Null(restoredSetting.Fingerprint);
        Assert.True(restoredSetting.Managed);
        Assert.Null(restoredSetting.BaseUrl);
        Assert.Null(restoredSetting.Username);
        Assert.Null(restoredSetting.ProtectedPassword);
        var restoredSource = (await target.OnecSources.FindAsync(source))!;
        Assert.Equal(current, restoredSource.CurrentGenerationId);
        Assert.Equal(current, restoredSource.WorkTypesGenerationId);
        Assert.Equal(units, restoredSource.UnitsGenerationId);
        Assert.Equal(projects, restoredSource.ProjectsGenerationId);
        Assert.Equal(empty, (await target.OnecSources.FindAsync(emptySource))!.CurrentGenerationId);
        Assert.Equal(4, await target.OnecGenerations.CountAsync());
        var restoredNode = await target.OnecNodes.SingleAsync(n => n.GenerationId == current && n.RefKey == node);
        Assert.Equal(node, restoredNode.RefKey);
        Assert.True(restoredNode.DeletionMark);
        Assert.Equal("Запас", restoredNode.ItemType);
        Assert.Equal(OnecSnapshotScope.Stock, restoredNode.VisibleIn);
        Assert.True(await target.OnecNodes.AnyAsync(n => n.GenerationId == current && n.RefKey == workType &&
            n.VisibleIn == OnecSnapshotScope.WorkTypes));
        Assert.True(await target.OnecNodes.AnyAsync(n => n.GenerationId == current && n.RefKey == unsupported &&
            n.ItemType == "Работа"));
        Assert.Equal("", (await target.OnecNodes.SingleAsync(n => n.RefKey == unusedUnit)).FullDescription);
        Assert.True(await target.OnecNodes.AnyAsync(n => n.GenerationId == projects && n.RefKey == project));
        var attempts = await target.OnecAttempts.OrderBy(a => a.CreatedAt).ToArrayAsync();
        Assert.Equal([success, failed, partial, failedProjects], attempts.Select(a => a.Id));
        Assert.All(attempts, a => Assert.Null(a.JobId));
        Assert.Equal("source-access-denied", attempts[1].ErrorCode);
        Assert.Equal(OnecSnapshotScope.Units, attempts[1].RevokedScope);
        Assert.Equal(OnecAttemptStatus.Failed, attempts[2].Status);
        Assert.Equal("invalid-source-tree", attempts[2].ProjectsError);
        Assert.Equal(OnecSnapshotScope.Projects, attempts[3].Scope);
        Assert.False(await target.Jobs.AnyAsync(j => j.Kind == JobKind.OnecNomenclatureRefresh));

        using var client = await Support.GrantedSignIn.WithPermissionsAsync(fixture,
            CorePermissions.OnecNomenclatureRead, CorePermissions.OnecNomenclatureRefresh,
            CorePermissions.CatalogRead, CorePermissions.CatalogEdit, CorePermissions.OnecHistoryRead,
            CorePermissions.OnecRead, CorePermissions.ConstructionsRead);
        const string root = "/api/onec/nomenclature";
        var status = await client.GetFromJsonAsync<JsonElement>(root + "/status");
        Assert.False(status.GetProperty("enabled").GetBoolean());
        Assert.Equal(partial, status.GetProperty("lastAttempt").GetProperty("id").GetGuid());
        Assert.Equal(partial, status.GetProperty("lastSuccess").GetProperty("id").GetGuid());
        var projectStatus = await client.GetFromJsonAsync<JsonElement>(root + "/status?direction=projects");
        Assert.Equal(failedProjects, projectStatus.GetProperty("lastAttempt").GetProperty("id").GetGuid());
        var snapshot = await client.GetFromJsonAsync<JsonElement>(root + "/snapshot");
        Assert.Equal(current, snapshot.GetProperty("generationId").GetGuid());
        Assert.Equal("complete", snapshot.GetProperty("coverage").GetString());
        Assert.Equal(node, snapshot.GetProperty("items")[0].GetProperty("refKey").GetGuid());
        using var refresh = await client.PostAsync(root + "/refresh", null);
        Assert.Equal(HttpStatusCode.Conflict, refresh.StatusCode);
        Assert.Equal(4, await target.OnecAttempts.CountAsync());
        Assert.False(await target.Jobs.AnyAsync(j => j.Kind == JobKind.OnecNomenclatureRefresh));
    }

    [Fact]
    public async Task BackupManifest_OnecNomenclature_AbsentSectionPreservesDataAndInvalidSectionRollsBack()
    {
        var source = Guid.NewGuid();
        var version = Guid.NewGuid();
        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.OnecSources.Add(new OnecSource { Id = source, Profile = "unf" });
            await db.SaveChangesAsync();
            var setting = await db.OnecSettings.SingleAsync();
            setting.SourceId = source;
            setting.Profile = "unf";
            setting.Version = version;
            setting.Fingerprint = "confirmed-test-route";
            setting.Enabled = true;
            await db.SaveChangesAsync();
        }

        var old = ManifestWith([]) with { IncludesProjectData = true };
        Assert.True((await ImportManifestZipAsync(old)).Success);
        var replacement = Guid.NewGuid();
        var invalid = new BackupOnecNomenclature(replacement,
            [new BackupOnecSource(replacement, "unf", null)],
            [new BackupOnecAttempt(Guid.NewGuid(), replacement, version, "Running",
                DateTimeOffset.UtcNow, null, DateTimeOffset.UtcNow, null, null, null, null)]);
        Assert.True((await ImportManifestZipAsync(old with
        {
            IncludesProjectData = false, OnecNomenclature = invalid,
        })).Success);
        Assert.False((await ImportManifestZipAsync(old with { OnecNomenclature = invalid })).Success);

        using var scopeAfterFailure = fixture.Services.CreateScope();
        var target = scopeAfterFailure.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(source, (await target.OnecSources.SingleAsync()).Id);
        var preserved = await target.OnecSettings.SingleAsync();
        Assert.Equal(source, preserved.SourceId);
        Assert.Equal(version, preserved.Version);
        Assert.True(preserved.Enabled);

        var empty = new BackupOnecNomenclature(null, [], []);
        Assert.True((await ImportManifestZipAsync(old with { OnecNomenclature = empty })).Success);
        Assert.False(await target.OnecSources.AnyAsync());
        Assert.False(await target.OnecSettings.Select(s => s.Enabled).SingleAsync());
    }

    private async Task<JsonElement> ExportTestManifestAsync(BackupScope backupScope)
    {
        using var scope = fixture.Services.CreateScope();
        var (stream, _) = await Backup(scope).ExportAsync(backupScope);
        await using var archiveStream = stream;
        using var zip = new ZipArchive(archiveStream, ZipArchiveMode.Read, leaveOpen: true);
        await using var entry = zip.GetEntry("manifest.json")!.Open();
        using var manifest = await JsonDocument.ParseAsync(entry);
        return manifest.RootElement.Clone();
    }
}
