using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Application.Backup;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Infrastructure.Backup;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Tests.Support;
using Mediator;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

[Collection("Integration")]
public sealed class RestoreWorkCatalogTypesTests(WorkCatalogRestoreHost host) : IClassFixture<WorkCatalogRestoreHost>
{
    private const string CardName = "Параллельная единица";
    private const string GroupName = "Параллельно сохранённая группа";
    private const string HolderCode = "ConcurrentUnitHolder";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CatalogCardAndNamesakeRestoreKeepOnlyTheWinningWrite(bool writeFirst)
    {
        await host.ResetDatabaseAsync();
        using var scope = host.Services.CreateScope();
        var unit = await CreateTypeAsync(scope, CoreRecordTypes.UnitCode);
        using var editor = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.CatalogEdit);
        async Task Write(CancellationToken ct)
        {
            using var response = await editor.PostAsJsonAsync("/api/common-data/", new
            {
                displayName = CardName,
                compositeTypeId = unit.Id,
                scope = "System",
                data = "{}",
            }, ct);
            Assert.Equal(writeFirst ? HttpStatusCode.OK : HttpStatusCode.Conflict, response.StatusCode);
        }

        ArrangeWrite(unit.Id, writeFirst, Write);
        var (report, copyId) = await RestoreNamesakeAsync(scope, unit);

        await AssertResultAsync(scope, report, unit.Id, copyId, writeFirst ? "уже занят" : null);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var cards = await db.DomainObjects.AsNoTracking().Where(row => row.DisplayName == CardName).ToListAsync();
        if (writeFirst) Assert.Equal(unit.Id, Assert.Single(cards).CompositeTypeId);
        else Assert.Empty(cards);
    }

    [Theory]
    [InlineData(true, "D")]
    [InlineData(true, "N")]
    [InlineData(false, "N")]
    public async Task SchemaReferenceAndNamesakeRestoreKeepOnlyTheWinningWrite(bool writeFirst, string idFormat)
    {
        await host.ResetDatabaseAsync();
        using var scope = host.Services.CreateScope();
        var unit = await CreateTypeAsync(scope, CoreRecordTypes.UnitCode);
        var form = await CreateTypeAsync(scope, HolderCode);
        using var editor = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.TypesEdit);
        var linked = $$"""{"fields":[{"key":"Ед","type":"complex","typeId":"{{unit.Id.ToString(idFormat)}}"}]}""";
        async Task Write(CancellationToken ct)
        {
            using var response = await editor.PutAsJsonAsync(
                $"/api/document-types/{form.Id}/schema", new { schema = linked }, ct);
            Assert.Equal(writeFirst ? HttpStatusCode.OK : HttpStatusCode.Conflict, response.StatusCode);
        }

        ArrangeWrite(unit.Id, writeFirst, Write);
        var (report, copyId) = await RestoreNamesakeAsync(scope, unit);

        await AssertResultAsync(scope, report, unit.Id, copyId, writeFirst ? "public.document_types.Schema" : null);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var saved = await db.DocumentTypes.AsNoTracking().SingleAsync(type => type.Id == form.Id);
        Assert.Equal(writeFirst, DocumentTypeSchemaReader.ReferencesType(saved.Schema, unit.Id));
        if (!writeFirst)
        {
            using var retry = await editor.PutAsJsonAsync($"/api/document-types/{form.Id}/schema", new { schema = linked });
            Assert.Equal(HttpStatusCode.Conflict, retry.StatusCode);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RestoreKeepsNamesakeEditedAfterHolderCheck(bool editGroup)
    {
        await host.ResetDatabaseAsync();
        using var scope = host.Services.CreateScope();
        var unit = await CreateTypeAsync(scope, CoreRecordTypes.UnitCode);
        using var editor = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.TypesEdit);
        const string changedSchema = """{"fields":[{"key":"Примечание","type":"string"}]}""";
        async Task Write(CancellationToken ct)
        {
            using var response = editGroup
                ? await editor.PutAsJsonAsync($"/api/document-types/{unit.Id}/group", new { group = GroupName }, ct)
                : await editor.PutAsJsonAsync($"/api/document-types/{unit.Id}/schema", new { schema = changedSchema }, ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        ArrangeWrite(unit.Id, writeFirst: false, Write);
        var (report, copyId) = await RestoreNamesakeAsync(scope, unit);

        await AssertResultAsync(scope, report, unit.Id, copyId, "изменился во время восстановления");
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var saved = await db.DocumentTypes.AsNoTracking().SingleAsync(type => type.Id == unit.Id);
        Assert.Equal(editGroup ? GroupName : null, saved.Group);
        Assert.Equal(editGroup ? 0 : 1, saved.Schema.RootElement.GetProperty("fields").GetArrayLength());
        if (!editGroup)
            Assert.Equal("Примечание", saved.Schema.RootElement.GetProperty("fields")[0].GetProperty("key").GetString());
    }

    private void ArrangeWrite(Guid typeId, bool writeFirst, Func<CancellationToken, Task> write)
    {
        host.BeforeTypeDelete.TypeId = typeId;
        host.BeforeTypeDelete.BeforeLock = writeFirst ? write : null;
        host.BeforeTypeDelete.AfterHolderCheck = writeFirst ? null : write;
    }

    private static async Task<DocumentType> CreateTypeAsync(IServiceScope scope, string code)
    {
        var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();
        return await mediator.Send(new CreateDocumentTypeCommand(
            code, code, DocumentTypeKind.Composite, null, JsonDocument.Parse("""{"fields":[]}""")));
    }

    private static async Task<(RestoreReport Report, Guid CopyId)> RestoreNamesakeAsync(
        IServiceScope scope, DocumentType unit)
    {
        var now = DateTimeOffset.UtcNow;
        using var options = JsonDocument.Parse("{}");
        var type = new BackupDocumentType(Guid.NewGuid(), unit.Code, unit.Name, nameof(DocumentTypeKind.Composite),
            null, false, unit.Schema.RootElement, options.RootElement, now, now, Module: "core");
        var manifest = new BackupManifest(BackupService.CurrentSchemaVersion, BackupService.CurrentAppVersion, now,
            DocumentTypes: [type], Templates: [], CatalogEntities: [], CommonDataEntries: [], KnowsDirectoryRoles: true);
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            await using var entry = zip.CreateEntry("manifest.json").Open();
            await JsonSerializer.SerializeAsync(entry, manifest);
        }
        stream.Position = 0;
        var report = await scope.ServiceProvider.GetRequiredService<BackupService>().ImportAsync(stream);
        return (report, type.Id);
    }

    private async Task AssertResultAsync(IServiceScope scope, RestoreReport report, Guid localId, Guid copyId, string? conflict)
    {
        Assert.Null(host.BeforeTypeDelete.BeforeLock);
        Assert.Null(host.BeforeTypeDelete.AfterHolderCheck);
        Assert.True(report.Success == (conflict is null), string.Join(" | ", report.Warnings));
        if (conflict is not null) Assert.Contains(report.Warnings, warning => warning.Contains(conflict));
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var saved = await db.DocumentTypes.AsNoTracking().SingleAsync(type => type.Code == CoreRecordTypes.UnitCode);
        Assert.Equal(conflict is null ? copyId : localId, saved.Id);
    }
}
