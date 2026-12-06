using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Application.Backup;
using BHS.CRG.Infrastructure.Onec;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static BHS.CRG.Tests.Onec.OnecNomenclatureApiTests;

namespace BHS.CRG.Tests.Integration;

public partial class BackupServiceTests
{
    [Fact]
    public async Task BackupManifest_OnecNomenclature_Matches_round_trip_and_can_be_changed_with_exchange_disabled()
    {
        var source = Guid.NewGuid();
        var other = Guid.NewGuid();
        var visible = Guid.NewGuid();
        var missing = Guid.NewGuid();
        var author = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        Guid generation;
        Guid activeCard;
        Guid archivedCard;
        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            activeCard = (await SeedMatchCardAsync(db, "Действующая")).Id;
            archivedCard = (await SeedMatchCardAsync(db, "Архивная", archived: true)).Id;
            generation = await PublishMatchesAsync(db, source, new OnecNode { RefKey = visible });
            await PublishMatchesAsync(db, other);
            await SelectMatchSourceAsync(db, source);
            db.OnecMatches.AddRange(Match(source, missing, archivedCard, author, now),
                Match(other, missing, activeCard, author, now), Match(other, visible, null, author, now));
            await db.SaveChangesAsync();
        }

        var exported = (await ExportOnecTestManifestAsync(BackupScope.Full)).Deserialize<BackupManifest>()!;
        Assert.Equal(3, exported.OnecNomenclature!.Matches!.Length);
        var path = MatchPath(source, generation, visible);
        using var original = await GrantedSignIn.WithPermissionsAsync(fixture,
            CorePermissions.OnecNomenclatureRead, CorePermissions.OnecNomenclatureMatch);
        var stale = VersionOf(await original.GetFromJsonAsync<JsonElement>(path));

        await fixture.ResetDatabaseAsync();
        var report = await ImportManifestZipAsync(exported);
        Assert.True(report.Success, string.Join("\n", report.Warnings));

        using var client = await GrantedSignIn.WithPermissionsAsync(fixture,
            CorePermissions.OnecNomenclatureRead, CorePermissions.OnecNomenclatureMatch);
        var restored = await client.GetFromJsonAsync<JsonElement>(MatchPath(source, generation, missing));
        Assert.Equal("missing", restored.GetProperty("externalStatus").GetString());
        Assert.Equal("archived", restored.GetProperty("target").GetProperty("status").GetString());
        Assert.Equal(author, restored.GetProperty("changedBy").GetGuid());
        Assert.InRange(restored.GetProperty("changedAt").GetDateTimeOffset(), now.AddTicks(-9), now);
        using var read = fixture.Services.CreateScope();
        var stored = read.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await stored.OnecSettings.Select(row => row.Enabled).SingleAsync());
        Assert.Equal(3, await stored.OnecMatches.CountAsync());
        Assert.Single(await stored.OnecMatches.Where(row => row.LocalPositionId == null).ToListAsync());
        Assert.Equal(HttpStatusCode.Conflict, (await ChangeMatchAsync(client, path, activeCard, stale)).StatusCode);
        var fresh = VersionOf(await client.GetFromJsonAsync<JsonElement>(path));
        (await ChangeMatchAsync(client, path, activeCard, fresh)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task BackupManifest_OnecNomenclature_Legacy_section_preserves_matches_and_rejects_replaced_sources()
    {
        var source = Guid.NewGuid();
        var missing = Guid.NewGuid();
        var author = Guid.NewGuid();
        Guid generation;
        Guid cardId;
        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            cardId = (await SeedMatchCardAsync(db, "Локальная")).Id;
            generation = await PublishMatchesAsync(db, source);
            await SelectMatchSourceAsync(db, source);
            db.OnecMatches.AddRange(Match(source, missing, cardId, author, DateTimeOffset.UtcNow),
                Match(source, Guid.NewGuid(), null, author, DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();
        }

        using var client = await GrantedSignIn.WithPermissionsAsync(fixture,
            CorePermissions.OnecNomenclatureRead, CorePermissions.OnecNomenclatureMatch);
        var path = MatchPath(source, generation, missing);
        var stale = VersionOf(await client.GetFromJsonAsync<JsonElement>(path));
        var exported = (await ExportOnecTestManifestAsync(BackupScope.Full)).Deserialize<BackupManifest>()!;
        var legacy = exported with { OnecNomenclature = exported.OnecNomenclature! with { Matches = null } };
        Assert.True((await ImportManifestZipAsync(legacy)).Success);
        Assert.Equal(HttpStatusCode.Conflict, (await ChangeMatchAsync(client, path, null, stale)).StatusCode);

        using var scopeAfter = fixture.Services.CreateScope();
        var stored = scopeAfter.ServiceProvider.GetRequiredService<AppDbContext>();
        var preserved = await stored.OnecMatches.AsNoTracking().ToListAsync();
        Assert.Equal(2, preserved.Count);
        Assert.All(preserved, match => Assert.Equal(author, match.ChangedBy));
        var version = await stored.OnecSettings.Select(row => row.Version).SingleAsync();
        var section = legacy.OnecNomenclature!;
        foreach (var bad in new[]
        {
            section with { SelectedSourceId = null, Sources = [] },
            section with { Sources = [section.Sources.Single() with { Profile = "other" }] },
            section with { Matches = [new(source, "Nomenclature", missing, Guid.NewGuid(),
                Guid.NewGuid(), author, DateTimeOffset.UtcNow)] }
        })
        {
            Assert.False((await ImportManifestZipAsync(legacy with { OnecNomenclature = bad })).Success);
            Assert.Equal(2, await stored.OnecMatches.CountAsync());
            Assert.Equal(version, await stored.OnecSettings.Select(row => row.Version).SingleAsync());
        }

        Assert.True((await ImportManifestZipAsync(legacy with { OnecNomenclature = null })).Success);
        Assert.True((await ImportManifestZipAsync(legacy with { IncludesProjectData = false })).Success);
        Assert.Equal(2, await stored.OnecMatches.CountAsync());
        Assert.True((await ImportManifestZipAsync(legacy with { OnecNomenclature = section with { Matches = [] } })).Success);
        Assert.False(await stored.OnecMatches.AnyAsync());
    }

    private static OnecMatch Match(Guid source, Guid key, Guid? target, Guid author, DateTimeOffset time) =>
        new() { SourceId = source, RefKey = key, LocalPositionId = target, Revision = Guid.NewGuid(),
            ChangedBy = author, ChangedAt = time };
}
