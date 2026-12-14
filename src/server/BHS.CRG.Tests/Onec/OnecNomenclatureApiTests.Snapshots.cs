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
