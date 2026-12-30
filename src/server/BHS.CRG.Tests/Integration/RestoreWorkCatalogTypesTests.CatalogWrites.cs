using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Objects;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public sealed partial class RestoreWorkCatalogTypesTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CatalogCreationAndTypeDeletionCannotBothSucceed(bool writerFirst)
    {
        await host.ResetDatabaseAsync();
        using var scope = host.Services.CreateScope();
        var type = await CreateTypeAsync(scope, "DirectoryBeingRemoved");
        using var editor = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.CatalogEdit);
        using var types = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.TypesEdit);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var gate = host.BeforeTypeDelete;
        gate.TypeId = type.Id;
        HttpStatusCode? concurrentStatus = null;

        try
        {
            if (writerFirst)
            {
                gate.BeforeCatalogInsert = async ct =>
                {
                    using var refused = await types.DeleteAsync($"/api/document-types/{type.Id}", ct);
                    concurrentStatus = refused.StatusCode;
                };
                using var created = await CreateCardAsync(deadline.Token);
                Assert.Equal(HttpStatusCode.OK, created.StatusCode);
                Assert.Equal(HttpStatusCode.Conflict, concurrentStatus);

                using var retry = await types.DeleteAsync($"/api/document-types/{type.Id}", deadline.Token);
                Assert.Equal(HttpStatusCode.Conflict, retry.StatusCode);
                var error = await retry.Content.ReadFromJsonAsync<JsonElement>(deadline.Token);
                Assert.Contains("Созданы объекты", error.GetProperty("error").GetString());
            }
            else
            {
                gate.AfterHolderCheck = async ct =>
                {
                    using var refused = await CreateCardAsync(ct);
                    concurrentStatus = refused.StatusCode;
                };
                using var removed = await types.DeleteAsync($"/api/document-types/{type.Id}", deadline.Token);
                Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
                Assert.Equal(HttpStatusCode.Conflict, concurrentStatus);
            }
        }
        finally
        {
            gate.BeforeCatalogInsert = null;
            gate.AfterHolderCheck = null;
        }

        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(writerFirst, await db.DocumentTypes.AnyAsync(row => row.Id == type.Id, deadline.Token));
        Assert.Equal(writerFirst, await db.DomainObjects.AnyAsync(row => row.CompositeTypeId == type.Id, deadline.Token));

        Task<HttpResponseMessage> CreateCardAsync(CancellationToken ct) =>
            editor.PostAsJsonAsync("/api/common-data/", new
            {
                compositeTypeId = type.Id, displayName = "Карточка нового справочника", scope = "System", data = "{}",
            }, ct);
    }

    [Fact]
    public async Task OrdinaryEditorCanArchiveAndDeleteARecordWithoutItsType()
    {
        await host.ResetDatabaseAsync();
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        using var data = JsonDocument.Parse("{}");
        var record = DomainObject.Create(Guid.NewGuid(), "Старая карточка без типа", data, CatalogScope.System, null);
        db.DomainObjects.Add(record);
        await db.SaveChangesAsync();
        using var editor = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.CatalogEdit);

        using var archived = await editor.PostAsync($"/api/common-data/{record.Id}/archive", null);
        Assert.Equal(HttpStatusCode.OK, archived.StatusCode);
        Assert.True((await db.DomainObjects.AsNoTracking().SingleAsync(row => row.Id == record.Id)).IsArchived);

        using var removed = await editor.DeleteAsync($"/api/common-data/{record.Id}");
        Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        Assert.False(await db.DomainObjects.AnyAsync(row => row.Id == record.Id));
    }
}
