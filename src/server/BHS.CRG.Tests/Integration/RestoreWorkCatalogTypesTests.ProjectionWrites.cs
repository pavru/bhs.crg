using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Application.Backup;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Objects;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public sealed partial class RestoreWorkCatalogTypesTests
{
    [Theory]
    [InlineData("projection", false)]
    [InlineData("projection", true)]
    [InlineData("write", false)]
    [InlineData("write", true)]
    [InlineData("stale", false)]
    [InlineData("stale", true)]
    public async Task RestoreProjectionAndCatalogWritesShareTheSchemaBoundary(string first, bool update)
    {
        await host.ResetDatabaseAsync();
        using var setup = host.Services.CreateScope();
        var units = await ProjectUnitAsync(setup);
        var type = await CreateTypeAsync(setup, "SupplierMaterials", schema: $$"""
            {"tags":["role.nomenclature"],"fields":[
              {"key":"Наименование","type":"string","tags":["identity"]},
              {"key":"КодПоставщика","title":"Артикул поставщика","type":"string","required":true},
              {"key":"ЕдПоставщика","type":"complex","typeId":"{{units.Id}}","required":true}]}
            """);
        var db = setup.ServiceProvider.GetRequiredService<AppDbContext>();
        var unit = DomainObject.Create(units.Id, "Штука", JsonDocument.Parse("{}"), CatalogScope.System, null);
        db.Add(unit);
        var existing = DomainObject.Create(type.Id, "Прежний материал", JsonSerializer.SerializeToDocument(new
        {
            Наименование = "Прежний материал", КодПоставщика = "old", ЕдПоставщика = WorkTypeSeed.Ref(unit),
        }), CatalogScope.System, null);
        if (update) db.Add(existing);
        await db.SaveChangesAsync();

        using var editor = await GrantedSignIn.WithPermissionsAsync(host,
            CorePermissions.CatalogRead, CorePermissions.CatalogEdit, CorePermissions.UnitsEdit);
        var gate = host.BeforeTypeDelete;
        gate.TypeId = type.Id;
        HttpStatusCode? status = null;
        RestoreReport? report = null;
        var manifest = CatalogCopy(CatalogDefinition("NeutralRestoreType", "Независимый тип из копии"));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            if (first == "projection") gate.BeforeProjectionUpdate = WriteAtGateAsync;
            if (first == "write") gate.BeforeLock = WriteAtGateAsync;
            if (first == "stale")
            {
                gate.BeforeReferenceLock = async _ => report = await RestoreAsync();
                await WriteAtGateAsync(deadline.Token);
            }
            else report = await RestoreAsync();
        }
        finally
        {
            gate.BeforeProjectionUpdate = null;
            gate.BeforeLock = null;
            gate.BeforeReferenceLock = null;
        }

        Assert.NotNull(report);
        Assert.True(report.Success, string.Join(" | ", report.Warnings));
        Assert.Equal(first == "projection" ? HttpStatusCode.Conflict
            : first == "write" ? HttpStatusCode.OK : HttpStatusCode.BadRequest, status);
        var saved = await db.DocumentTypes.AsNoTracking().SingleAsync(row => row.Id == type.Id);
        Assert.Equal(first == "write" ? SchemaEditLevel.Open : SchemaEditLevel.Extendable, saved.EditLevel);
        Assert.Equal(first != "write", Assert.Single(DocumentTypeSchemaReader.OwnFields(saved.Schema),
            field => field.Key == "ЕдПоставщика").ReferenceOnly);
        Assert.Equal(first == "write", await db.DomainObjects.AnyAsync(row => row.CompositeTypeId == type.Id
            && row.DisplayName == CardName, deadline.Token));

        async Task<RestoreReport> RestoreAsync()
        {
            using var scope = host.Services.CreateScope();
            return await RestoreManifestAsync(scope, manifest);
        }

        async Task WriteAtGateAsync(CancellationToken ct)
        {
            using var request = new HttpRequestMessage(update ? HttpMethod.Put : HttpMethod.Post,
                update ? $"/api/common-data/{existing.Id}" : "/api/common-data/")
            {
                Content = JsonContent.Create(new
                {
                    compositeTypeId = type.Id, displayName = CardName, scope = "System",
                    data = JsonSerializer.Serialize(new
                    {
                        Наименование = CardName, КодПоставщика = "inline", ЕдПоставщика = new { Наименование = "шт" },
                    }),
                }),
            };
            if (update) request.Headers.TryAddWithoutValidation("If-Match", existing.Version);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
            using var response = await editor.SendAsync(request, linked.Token);
            status = response.StatusCode;
        }
    }

    [Fact]
    public async Task RestoringUnrelatedTypeDoesNotBlockFactoryCatalogWrites()
    {
        await host.ResetDatabaseAsync();
        using var setup = host.Services.CreateScope();
        var unit = await ProjectUnitAsync(setup);
        using var editor = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.CatalogEdit, CorePermissions.UnitsEdit);
        var gate = host.BeforeTypeDelete;
        HttpStatusCode? status = null;
        gate.AfterTypeLocks = async token =>
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            using var response = await editor.PostAsJsonAsync("/api/common-data/", new
            {
                compositeTypeId = unit.Id, displayName = CardName, scope = "System", data = "{}",
            }, deadline.Token);
            status = response.StatusCode;
        };
        try
        {
            var report = await RestoreManifestAsync(setup, CatalogCopy(CatalogDefinition("OrdinaryType", "Обычный тип")));
            Assert.True(report.Success, string.Join(" | ", report.Warnings));
            Assert.Equal(HttpStatusCode.OK, status);
        }
        finally { gate.AfterTypeLocks = null; }
    }
}
