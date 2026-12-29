using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Application.Backup;
using BHS.CRG.Application.Documents;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Common;
using BHS.CRG.Domain.DataSets;
using BHS.CRG.Domain.Recognition;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public sealed partial class RestoreWorkCatalogTypesTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RestoreProfileNamesakeAndMaterializationUseTheSameLockOrder(bool writeFirst)
    {
        await host.ResetDatabaseAsync();
        using var setup = host.Services.CreateScope();
        var target = await CreateTypeAsync(setup, "PdfSourceNamesake");
        var db = setup.ServiceProvider.GetRequiredService<AppDbContext>();
        using var fields = JsonDocument.Parse("[]");
        var profile = RecognitionProfile.CreateBuiltIn($"namesake-invoice-{writeFirst}", "Профиль", RecognitionProfileKind.Invoice,
            "costs", fields, null, null, "fixture");
        var file = DataSetFile.Create("PDF", DataSetFormat.Pdf, "profile-rebind.pdf", CatalogScope.System, null);
        file.SetRecognitionProfiles(JsonSerializer.Serialize(new Dictionary<string, Guid> { [profile.Kind.ToString()] = profile.Id }));
        var source = file.AddSource("Шапка", PdfProfiles.InvoiceHeaderMarker, "[]", 0);
        db.RecognitionProfiles.Add(profile);
        db.DataSetFiles.Add(file);
        await db.SaveChangesAsync();

        var copiedId = Guid.NewGuid();
        var copiedProfile = new BackupRecognitionProfile(Guid.NewGuid(), profile.Name, profile.Code, profile.Kind.ToString(),
            fields.RootElement, null, true, true, profile.CreatedAt, profile.UpdatedAt, Module: profile.Module);
        var manifest = ReplacementManifest(target, copiedId, target.Schema.RootElement) with
        {
            RecognitionProfiles = [copiedProfile],
        };

        ArrangeWrite(target.Id, writeFirst, async ct =>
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
        var report = await RestoreManifestAsync(importing, manifest);
        Assert.True(report.Success == !writeFirst, string.Join(" | ", report.Warnings));
        if (writeFirst) Assert.Contains(report.Warnings, warning => warning.Contains("dataset_sources.MaterializeTypeId"));
        Assert.Equal(writeFirst ? target.Id : copiedId,
            await db.DocumentTypes.Where(type => type.Code == target.Code).Select(type => type.Id).SingleAsync());
        Assert.Equal(writeFirst ? target.Id : null,
            await db.DataSetSources.Where(row => row.Id == source.Id).Select(row => row.MaterializeTypeId).SingleAsync());
        var map = await db.DataSetFiles.Where(item => item.Id == file.Id).Select(item => item.RecognitionProfiles).SingleAsync();
        var profileId = writeFirst ? profile.Id : copiedProfile.Id;
        Assert.Contains(profileId.ToString(), map);
        Assert.True(await db.RecognitionProfiles.AnyAsync(item => item.Id == profileId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ContinueSourceAndCatalogInsertUseTheSameLockOrder(bool writeFirst)
    {
        await host.ResetDatabaseAsync();
        using var setup = host.Services.CreateScope();
        var target = await CreateTypeAsync(setup, CoreRecordTypes.UnitCode);
        var identity = setup.ServiceProvider.GetRequiredService<InstanceIdentityStore>();
        var before = await identity.ReadAsync(default);
        var next = Guid.NewGuid();
        var copiedId = Guid.NewGuid();
        var manifest = ReplacementManifest(target, copiedId, target.Schema.RootElement) with
        {
            IncludesProjectData = true, InstanceId = next, ModuleData = [],
            Constructions = [], Sections = [], DocumentSets = [], Documents = [], DocumentSetPlans = [], WorkPlanItems = [],
            DataSetFiles = [], DataSetSources = [], DataSetBindings = [], Reconciliations = [], MaterialQualityLinks = [],
            PeriodClosures = [],
        };
        using var editor = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.CatalogEdit);
        ArrangeWrite(target.Id, writeFirst, async ct =>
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
        var report = await RestoreManifestAsync(importing, manifest, before.Version);
        await AssertResultAsync(setup, report, target.Id, copiedId, writeFirst ? "уже занят" : null);
        Assert.Equal(writeFirst ? before.InstanceId : next, (await identity.ReadAsync(default)).InstanceId);
        var db = setup.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(writeFirst ? 1 : 0, await db.DomainObjects.CountAsync(row => row.DisplayName == CardName));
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
