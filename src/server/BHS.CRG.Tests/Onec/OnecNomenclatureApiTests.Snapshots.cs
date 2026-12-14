using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Infrastructure.Onec;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Onec;

public sealed partial class OnecNomenclatureApiTests
{
    [Fact]
    public async Task Projects_status_and_snapshot_do_not_require_catalog_permission()
    {
        using var services = fixture.Services.CreateScope();
        var db = services.ServiceProvider.GetRequiredService<AppDbContext>();
        var sourceId = Guid.NewGuid();
        var generationId = Guid.NewGuid();
        var stockGenerationId = Guid.NewGuid();
        var project = Guid.NewGuid();
        db.OnecSources.Add(new OnecSource
            { Id = sourceId, Profile = Profile, ProjectsGenerationId = generationId, CurrentGenerationId = stockGenerationId });
        db.OnecGenerations.AddRange(
            new OnecGeneration { Id = generationId, SourceId = sourceId, PublishedAt = DateTimeOffset.UtcNow,
                Kind = OnecSnapshotKind.Projects, PublishedScope = OnecSnapshotScope.Projects },
            new OnecGeneration { Id = stockGenerationId, SourceId = sourceId, PublishedAt = DateTimeOffset.UtcNow,
                Kind = OnecSnapshotKind.Nomenclature });
        db.OnecNodes.Add(new OnecNode { GenerationId = generationId, Kind = OnecEntityKind.Project, RefKey = project });
        db.OnecAttempts.Add(new OnecAttempt
        {
            Id = Guid.NewGuid(), SourceId = sourceId, Scope = OnecSnapshotScope.Projects | OnecSnapshotScope.Stock,
            RevokedScope = OnecSnapshotScope.Stock, Status = OnecAttemptStatus.Failed, ErrorCode = "access-revoked",
            CreatedAt = DateTimeOffset.UtcNow, FinishedAt = DateTimeOffset.UtcNow, ProjectCount = 1,
        });
        await db.SaveChangesAsync();
        await SelectMatchSourceAsync(db, sourceId);

        using var reader = await GrantedSignIn.WithPermissionsAsync(fixture,
            CorePermissions.OnecRead, CorePermissions.OnecRefresh, CorePermissions.ConstructionsRead,
            CorePermissions.ConstructionsEdit);
        var status = await reader.GetFromJsonAsync<JsonElement>(Root + "/status?direction=projects");
        Assert.Equal(generationId, status.GetProperty("generationId").GetGuid());
        Assert.Equal("Succeeded", status.GetProperty("lastAttempt").GetProperty("status").GetString());
        var snapshot = await reader.GetFromJsonAsync<JsonElement>(Root + "/snapshot?direction=projects");
        Assert.Equal(project, snapshot.GetProperty("items")[0].GetProperty("refKey").GetGuid());
        using var denied = await reader.GetAsync(Root + "/snapshot");
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        using var stockReader = await GrantedSignIn.WithPermissionsAsync(fixture,
            CorePermissions.OnecRead, CorePermissions.CatalogRead);
        var stockStatus = await stockReader.GetFromJsonAsync<JsonElement>(Root + "/status");
        var attempt = stockStatus.GetProperty("lastAttempt");
        Assert.Equal("Failed", attempt.GetProperty("status").GetString());
        Assert.Equal("access-revoked", attempt.GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task Legacy_access_sees_incomplete_stock_and_cannot_read_the_full_units_direction()
    {
        var sourceId = Guid.NewGuid();
        var stockId = Guid.NewGuid();
        var unitsId = Guid.NewGuid();
        var key = Guid.NewGuid();
        using var services = fixture.Services.CreateScope();
        var db = services.ServiceProvider.GetRequiredService<AppDbContext>();
        db.OnecSources.Add(new OnecSource
            { Id = sourceId, Profile = Profile, CurrentGenerationId = stockId, UnitsGenerationId = unitsId });
        db.OnecGenerations.AddRange(
            new OnecGeneration { Id = stockId, SourceId = sourceId, PublishedAt = DateTimeOffset.UtcNow },
            new OnecGeneration { Id = unitsId, SourceId = sourceId, PublishedAt = DateTimeOffset.UtcNow,
                Kind = OnecSnapshotKind.Units, PublishedScope = OnecSnapshotScope.Units });
        db.OnecNodes.AddRange(
            new OnecNode { GenerationId = stockId, RefKey = Guid.NewGuid(), Description = "Старая позиция" },
            new OnecNode { GenerationId = unitsId, RefKey = key, Kind = OnecEntityKind.Unit,
                Description = "Неиспользуемая единица" });
        await db.SaveChangesAsync();
        await SelectMatchSourceAsync(db, sourceId);

        using var legacy = await GrantedSignIn.WithPermissionsAsync(fixture,
            CorePermissions.OnecNomenclatureRead, CorePermissions.CatalogRead, CorePermissions.CatalogEdit);
        var old = await legacy.GetFromJsonAsync<JsonElement>(Root + "/snapshot");
        Assert.Equal("incomplete", old.GetProperty("coverage").GetString());
        Assert.Equal("Старая позиция", old.GetProperty("items")[0].GetProperty("description").GetString());
        using var denied = await legacy.GetAsync(Root + "/snapshot?direction=units");
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var pinned = await legacy.GetAsync(Root + $"/snapshot?generationId={unitsId}");
        Assert.Equal(HttpStatusCode.Conflict, pinned.StatusCode);

        using var reader = await GrantedSignIn.WithPermissionsAsync(fixture,
            CorePermissions.OnecRead, CorePermissions.CatalogRead);
        var units = await reader.GetFromJsonAsync<JsonElement>(Root + "/snapshot?direction=units");
        Assert.Equal("complete", units.GetProperty("coverage").GetString());
        Assert.Equal(key, units.GetProperty("items")[0].GetProperty("refKey").GetGuid());
        Assert.Equal(0, await db.OnecAttempts.CountAsync());
    }
}
