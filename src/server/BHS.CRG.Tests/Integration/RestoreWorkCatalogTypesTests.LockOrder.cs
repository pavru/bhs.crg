using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Application.Backup;
using BHS.CRG.Application.Documents;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Common;
using BHS.CRG.Domain.DataSets;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Recognition;
using BHS.CRG.Infrastructure.Backup;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public sealed partial class RestoreWorkCatalogTypesTests
{
    private const string DuplicateCode = "DuplicateArchiveTypeCode";
    private const string ContinueSourceMode = "continue-source";
    private const string StaleIdentityMessage = "Идентичность экземпляра уже изменилась";
    private const string OccupiedTargetMessage = "только на чистом назначении";

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task RestoreProfileNamesakeAndMaterializationUseTheSameLockOrder(bool writeFirst, bool renameInPlace)
    {
        await host.ResetDatabaseAsync();
        using var setup = host.Services.CreateScope();
        var target = await CreateTypeAsync(setup, "PdfSourceNamesake");
        var db = setup.ServiceProvider.GetRequiredService<AppDbContext>();
        using var fields = JsonDocument.Parse("[]");
        var profile = RecognitionProfile.CreateBuiltIn($"namesake-invoice-{writeFirst}-{renameInPlace}", "Профиль", RecognitionProfileKind.Invoice,
            "costs", fields, null, null, "fixture");
        var file = DataSetFile.Create("PDF", DataSetFormat.Pdf, "profile-rebind.pdf", CatalogScope.System, null);
        file.SetRecognitionProfiles(JsonSerializer.Serialize(new Dictionary<string, Guid> { [profile.Kind.ToString()] = profile.Id }));
        var source = file.AddSource("Шапка", PdfProfiles.InvoiceHeaderMarker, "[]", 0);
        db.RecognitionProfiles.Add(profile);
        db.DataSetFiles.Add(file);
        await db.SaveChangesAsync();

        var copiedProfile = new BackupRecognitionProfile(Guid.NewGuid(), profile.Name, profile.Code, profile.Kind.ToString(),
            fields.RootElement, null, true, true, profile.CreatedAt, profile.UpdatedAt, Module: profile.Module);
        var manifest = CopyWithTypeUpdate(target, renameInPlace) with
        {
            RecognitionProfiles = [copiedProfile],
        };

        ArrangeWriteAtRestoreGate(target.Id, writeFirst, "UPDATE dataset_files", async ct =>
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            using var editor = host.Services.CreateScope();
            var svc = DataSets(editor);
            if (writeFirst)
                Assert.Equal(target.Id, (await svc.SetMaterializationAsync(source.Id, target.Id,
                    new(), null, null, deadline.Token))!.MaterializeTypeId);
            else
                await Assert.ThrowsAsync<ConflictException>(() => svc.SetMaterializationAsync(source.Id, target.Id,
                    new(), null, null, deadline.Token));
        });

        using var importing = host.Services.CreateScope();
        var report = await RestoreAfterRacingWriteAsync(importing, manifest);
        var restoreWins = renameInPlace || !writeFirst;
        Assert.True(report.Success == restoreWins, string.Join(" | ", report.Warnings));
        if (!restoreWins) Assert.Contains(report.Warnings, warning => warning.Contains("dataset_sources.MaterializeTypeId"));
        await AssertRestoredCodeAsync(db, target, manifest.DocumentTypes[0], restoreWins);
        Assert.Equal(writeFirst ? target.Id : null,
            await db.DataSetSources.Where(row => row.Id == source.Id).Select(row => row.MaterializeTypeId).SingleAsync());
        var map = await db.DataSetFiles.Where(item => item.Id == file.Id).Select(item => item.RecognitionProfiles).SingleAsync();
        var profileId = restoreWins ? copiedProfile.Id : profile.Id;
        Assert.Contains(profileId.ToString(), map);
        Assert.True(await db.RecognitionProfiles.AnyAsync(item => item.Id == profileId));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task ContinueSourceAndCatalogInsertUseTheSameLockOrder(bool writeFirst, bool renameInPlace)
    {
        await host.ResetDatabaseAsync();
        using var setup = host.Services.CreateScope();
        var target = renameInPlace
            ? await CreateTypeAsync(setup, "ContinueSourceCatalog")
            : await ProjectUnitAsync(setup);
        var identity = setup.ServiceProvider.GetRequiredService<InstanceIdentityStore>();
        var before = await identity.ReadAsync(default);
        var next = Guid.NewGuid();
        var manifest = WithProjectSections(CopyWithTypeUpdate(target, renameInPlace), next);
        using var editor = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.CatalogEdit, CorePermissions.UnitsEdit);
        ArrangeWriteAtRestoreGate(target.Id, writeFirst, "LOCK TABLE constructions", async ct =>
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            using var response = await editor.PostAsJsonAsync("/api/common-data/", new
            {
                compositeTypeId = target.Id, displayName = CardName, scope = "System", data = "{}",
            }, deadline.Token);
            Assert.Equal(writeFirst ? HttpStatusCode.OK : HttpStatusCode.Conflict, response.StatusCode);
        });

        using var importing = host.Services.CreateScope();
        var report = await RestoreAfterRacingWriteAsync(importing, manifest, before.Version);
        var restoreWins = renameInPlace || !writeFirst;
        Assert.True(report.Success == restoreWins, string.Join(" | ", report.Warnings));
        if (!restoreWins) Assert.Contains(report.Warnings, warning => warning.Contains("public.domain_objects.CompositeTypeId"));
        Assert.Equal(restoreWins ? next : before.InstanceId, (await identity.ReadAsync(default)).InstanceId);
        var db = setup.ServiceProvider.GetRequiredService<AppDbContext>();
        await AssertRestoredCodeAsync(db, target, manifest.DocumentTypes[0], restoreWins);
        Assert.Equal(writeFirst ? 1 : 0, await db.DomainObjects.CountAsync(row => row.DisplayName == CardName));
    }

    [Theory]
    [InlineData("preserve-target", 0, false, null)]
    [InlineData(ContinueSourceMode, 0, false, null)]
    [InlineData(ContinueSourceMode, -1, false, StaleIdentityMessage)]
    [InlineData(ContinueSourceMode, 0, true, OccupiedTargetMessage)]
    public async Task RestoreChecksContinuationBeforeReportingDuplicateTypeCode(
        string identityMode, int versionOffset, bool occupied, string? conflict)
    {
        await host.ResetDatabaseAsync();
        using var setup = host.Services.CreateScope();
        var target = await CreateTypeAsync(setup, DuplicateCode);
        var identity = setup.ServiceProvider.GetRequiredService<InstanceIdentityStore>();
        var before = await identity.ReadAsync(default);
        var db = setup.ServiceProvider.GetRequiredService<AppDbContext>();
        var construction = Construction.Create("Занятая стройка", Guid.NewGuid());
        if (occupied)
        {
            db.Constructions.Add(construction);
            await db.SaveChangesAsync();
        }
        var manifest = ReplacementManifest(target, Guid.NewGuid(), target.Schema.RootElement);
        var duplicate = manifest.DocumentTypes[0] with { Id = Guid.NewGuid() };
        manifest = WithProjectSections(manifest with { DocumentTypes = [manifest.DocumentTypes[0], duplicate] }, Guid.NewGuid());

        var report = await RestoreOverHttpAsync(setup, manifest, identityMode, before.Version + versionOffset, conflict);
        if (conflict is null)
        {
            Assert.NotNull(report);
            Assert.Contains(report.Warnings, warning => warning.Contains("повторяется код типа") && warning.Contains(DuplicateCode));
        }

        Assert.Equal(target.Id, await db.DocumentTypes.Where(type => type.Code == DuplicateCode).Select(type => type.Id).SingleAsync());
        Assert.Equal(before, await identity.ReadAsync(default));
        Assert.Equal(occupied, await db.Constructions.AnyAsync(item => item.Id == construction.Id));
    }

    [Theory]
    [InlineData(false, 0, null, "пустое определение типа")]
    [InlineData(false, -1, StaleIdentityMessage, null)]
    [InlineData(true, 0, null, "отсутствует список типов")]
    [InlineData(true, -1, StaleIdentityMessage, null)]
    public async Task ContinueSourceChecksVersionBeforeReportingMissingType(
        bool missingList, int versionOffset, string? conflict, string? warning)
    {
        await host.ResetDatabaseAsync();
        using var setup = host.Services.CreateScope();
        var target = await CreateTypeAsync(setup, "MissingTypeInCopy");
        var identity = setup.ServiceProvider.GetRequiredService<InstanceIdentityStore>();
        var before = await identity.ReadAsync(default);
        var manifest = ReplacementManifest(target, Guid.NewGuid(), target.Schema.RootElement) with
        {
            DocumentTypes = missingList ? null! : [null!],
        };
        manifest = WithProjectSections(manifest, Guid.NewGuid());

        var report = await RestoreOverHttpAsync(setup, manifest, ContinueSourceMode, before.Version + versionOffset, conflict);
        if (warning is not null)
        {
            Assert.NotNull(report);
            Assert.Contains(report.Warnings, item => item.Contains(warning));
        }
        Assert.Equal(before, await identity.ReadAsync(default));
    }

    [Theory]
    [InlineData(false, -1, StaleIdentityMessage)]
    [InlineData(true, 0, OccupiedTargetMessage)]
    public async Task ContinueSourceRejectsStaleVersionOrOccupiedTargetWhileTypeLockIsHeld(
        bool occupied, int versionOffset, string conflict)
    {
        await host.ResetDatabaseAsync();
        using var setup = host.Services.CreateScope();
        var target = await CreateTypeAsync(setup, "LockedTypeInCopy");
        var identity = setup.ServiceProvider.GetRequiredService<InstanceIdentityStore>();
        var before = await identity.ReadAsync(default);
        var manifest = WithProjectSections(CopyWithTypeUpdate(target, renameInPlace: true), Guid.NewGuid());
        var db = setup.ServiceProvider.GetRequiredService<AppDbContext>();
        var construction = Construction.Create("Занятая стройка", Guid.NewGuid());
        if (occupied)
        {
            db.Constructions.Add(construction);
            await db.SaveChangesAsync();
        }
        await using var holding = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlAsync($"""
            SELECT pg_advisory_xact_lock({AdvisoryLockKeys.CatalogTypeReplacement}, hashtext(CAST({target.Id} AS text)))
            """);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await RestoreOverHttpAsync(setup, manifest, ContinueSourceMode, before.Version + versionOffset, conflict, deadline.Token);
        Assert.Equal(before, await identity.ReadAsync(default));
        Assert.Equal(occupied, await db.Constructions.AnyAsync(item => item.Id == construction.Id));
    }

    [Fact]
    public async Task ContinueSourceRechecksDestinationAfterWaitingForTypes()
    {
        await host.ResetDatabaseAsync();
        using var setup = host.Services.CreateScope();
        var target = await CreateTypeAsync(setup, "TypeBeforeDestinationWasOccupied");
        var identity = setup.ServiceProvider.GetRequiredService<InstanceIdentityStore>();
        var before = await identity.ReadAsync(default);
        var manifest = WithProjectSections(CopyWithTypeUpdate(target, renameInPlace: true), Guid.NewGuid());
        var construction = Construction.Create("Стройка до взятия замка", Guid.NewGuid());
        ArrangeWrite(target.Id, writeFirst: true, async ct =>
        {
            using var editor = host.Services.CreateScope();
            var db = editor.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Constructions.Add(construction);
            await db.SaveChangesAsync(ct);
        });

        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await RestoreOverHttpAsync(setup, manifest, ContinueSourceMode, before.Version, OccupiedTargetMessage, deadline.Token);
            Assert.Null(host.BeforeTypeDelete.BeforeLock);
        }
        finally
        {
            host.BeforeTypeDelete.BeforeLock = null;
        }

        var db = setup.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.True(await db.Constructions.AnyAsync(item => item.Id == construction.Id));
        await AssertRestoredCodeAsync(db, target, manifest.DocumentTypes[0], applied: false);
        Assert.Equal(before, await identity.ReadAsync(default));
    }

    [Fact]
    public async Task RestoreRecreatesTypeWithEmptyCodeFromStandardExport()
    {
        await host.ResetDatabaseAsync();
        using var editor = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.TypesEdit);
        using var response = await editor.PostAsJsonAsync("/api/document-types/", new
        {
            name = "Тип с пустым кодом",
            code = string.Empty,
            kind = "Composite",
            schema = """{"fields":[]}""",
            module = "core",
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var setup = host.Services.CreateScope();
        var db = setup.ServiceProvider.GetRequiredService<AppDbContext>();
        var emptyCode = db.DocumentTypes.AsNoTracking().Where(type => type.Code == string.Empty);
        var originalId = await emptyCode.Select(type => type.Id).SingleAsync();
        var (stream, _) = await setup.ServiceProvider.GetRequiredService<BackupService>().ExportAsync(BackupScope.Configuration);
        using var archive = stream;
        Assert.Equal(1, await emptyCode.ExecuteDeleteAsync());

        archive.Position = 0;
        using var importing = host.Services.CreateScope();
        var report = await importing.ServiceProvider.GetRequiredService<BackupService>().ImportAsync(archive);
        Assert.True(report.Success, string.Join(" | ", report.Warnings));
        Assert.Equal(originalId, await emptyCode.Select(type => type.Id).SingleAsync());
    }

    private async Task<RestoreReport?> RestoreOverHttpAsync(IServiceScope setup, BackupManifest manifest,
        string identityMode, long version, string? conflict, CancellationToken ct = default)
    {
        using var archive = new MemoryStream();
        await PackManifestAsync(archive, manifest);
        var store = setup.ServiceProvider.GetRequiredService<BackupFileStore>();
        var file = await store.AcceptUploadAsync(archive, $"restore-type-{Guid.NewGuid():N}.zip", ct);
        try
        {
            using var admin = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.SystemManage);
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/backup/restore")
            {
                Content = JsonContent.Create(new { file.FileName, identityMode }),
            };
            if (identityMode == ContinueSourceMode)
                request.Headers.TryAddWithoutValidation("If-Match", version.ToString(CultureInfo.InvariantCulture));
            using var response = await admin.SendAsync(request, ct);
            if (conflict is not null)
            {
                Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
                var error = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
                Assert.Contains(conflict, error.GetProperty("error").GetString());
                return null;
            }
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var report = await response.Content.ReadFromJsonAsync<RestoreReport>(ct);
            Assert.NotNull(report);
            Assert.False(report.Success);
            return report;
        }
        finally
        {
            store.Delete(file.FileName);
        }
    }

    private static BackupManifest CopyWithTypeUpdate(DocumentType target, bool renameInPlace)
    {
        var manifest = ReplacementManifest(target, renameInPlace ? target.Id : Guid.NewGuid(), target.Schema.RootElement);
        return renameInPlace
            ? manifest with { DocumentTypes = [manifest.DocumentTypes[0] with { Code = target.Code + "Renamed" }] }
            : manifest;
    }

    private static BackupManifest WithProjectSections(BackupManifest manifest, Guid instanceId) => manifest with
    {
        IncludesProjectData = true, InstanceId = instanceId, ModuleData = [],
        Constructions = [], Sections = [], DocumentSets = [], Documents = [], DocumentSetPlans = [], WorkPlanItems = [],
        DataSetFiles = [], DataSetSources = [], DataSetBindings = [], Reconciliations = [], MaterialQualityLinks = [],
        PeriodClosures = [],
    };

    private static async Task AssertRestoredCodeAsync(AppDbContext db, DocumentType local, BackupDocumentType copy, bool applied)
    {
        var code = applied ? copy.Code : local.Code;
        var id = applied ? copy.Id : local.Id;
        Assert.Equal(id, await db.DocumentTypes.Where(type => type.Code == code).Select(type => type.Id).SingleAsync());
        if (code != local.Code) Assert.False(await db.DocumentTypes.AnyAsync(type => type.Code == local.Code));
    }

    private void ArrangeWriteAtRestoreGate(Guid typeId, bool writeFirst, string gate, Func<CancellationToken, Task> write)
    {
        host.BeforeTypeDelete.TypeId = typeId;
        host.BeforeTypeDelete.BeforeLock = writeFirst ? write : null;
        host.BeforeTypeDelete.AfterRestoreGate = writeFirst ? null : (gate, write);
    }

    private async Task<RestoreReport> RestoreAfterRacingWriteAsync(IServiceScope importing, BackupManifest manifest, long? version = null)
    {
        try
        {
            var report = await RestoreManifestAsync(importing, manifest, version);
            Assert.Null(host.BeforeTypeDelete.BeforeLock);
            Assert.Null(host.BeforeTypeDelete.AfterRestoreGate);
            return report;
        }
        finally
        {
            host.BeforeTypeDelete.BeforeLock = null;
            host.BeforeTypeDelete.AfterRestoreGate = null;
        }
    }

    [Fact]
    public async Task RestoreRejectsNamesakeCreatedAfterPlanningTypeLocks()
    {
        await host.ResetDatabaseAsync();
        using var setup = host.Services.CreateScope();
        var present = await CreateTypeAsync(setup, "ExistingNamesake");
        var other = await CreateTypeAsync(setup, "OtherNamesake");
        var manifest = ReplacementManifest(present, Guid.NewGuid(), present.Schema.RootElement);
        var otherCopy = ReplacementManifest(other, Guid.NewGuid(), other.Schema.RootElement).DocumentTypes[0];
        var lateCopy = manifest.DocumentTypes[0] with { Id = Guid.NewGuid(), Code = "LateNamesake", Name = "LateNamesake" };
        manifest = manifest with { DocumentTypes = [.. manifest.DocumentTypes, otherCopy, lateCopy] };
        ArrangeWrite(present.Id, writeFirst: true, async _ =>
        {
            using var editor = host.Services.CreateScope();
            await CreateTypeAsync(editor, lateCopy.Code);
        });

        var report = await RestoreManifestAsync(setup, manifest);
        Assert.False(report.Success);
        Assert.Contains(report.Warnings, warning => warning.Contains("LateNamesake") && warning.Contains("изменился"));
        var db = setup.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(2, await db.DocumentTypes.CountAsync(item => item.Id == present.Id || item.Id == other.Id));
        Assert.True(await db.DocumentTypes.AnyAsync(item => item.Code == lateCopy.Code && item.Id != lateCopy.Id));
    }
}
