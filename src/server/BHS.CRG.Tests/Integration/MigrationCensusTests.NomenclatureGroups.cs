using BHS.CRG.Infrastructure.Onec;
using BHS.CRG.Tests.Onec;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace BHS.CRG.Tests.Integration;

public partial class MigrationCensusTests
{
    [Fact]
    public async Task NomenclatureGroups_MigrationPreservesArchivedPositionAndOnecSnapshot()
    {
        await using var db = await CreateDatabaseAsync("nomen_groups");
        var known = db.Database.GetMigrations().ToList();
        var index = known.FindIndex(name => name.EndsWith("_NomenclatureGroups", StringComparison.Ordinal));
        Assert.True(index > 0);
        await db.GetService<IMigrator>().MigrateAsync(known[index - 1]);
        var card = await OnecNomenclatureApiTests.SeedMatchCardAsync(db, "Архивная позиция", archived: true);
        var source = Guid.NewGuid();
        var generation = Guid.NewGuid();
        var node = Guid.NewGuid();
        db.OnecSources.Add(new OnecSource { Id = source, Profile = "unf", CurrentGenerationId = generation });
        db.OnecGenerations.Add(new OnecGeneration { Id = generation, SourceId = source, PublishedAt = DateTimeOffset.UtcNow });
        db.OnecNodes.Add(new OnecNode { GenerationId = generation, RefKey = node });
        db.OnecMatches.Add(new OnecMatch
        {
            SourceId = source, RefKey = node, LocalPositionId = card.Id,
            Revision = Guid.NewGuid(), ChangedBy = Guid.NewGuid(), ChangedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();

        await db.Database.MigrateAsync();
        Assert.False(await db.DomainObjects.AnyAsync(row => row.CompositeTypeId ==
            BHS.CRG.Domain.Catalog.ClassificationTrees.GroupTypeId));
        Assert.False(await db.NomenclatureGroupSets.AnyAsync());
        Assert.False(await db.NomenclatureGroupMemberships.AnyAsync());
        var retained = await db.DomainObjects.AsNoTracking().SingleAsync(record => record.Id == card.Id);
        Assert.True(retained.IsArchived);
        Assert.Equal(card.Version, retained.Version);
        Assert.Equal(generation, await db.OnecSources.Select(x => x.CurrentGenerationId).SingleAsync());
        Assert.Equal(node, await db.OnecNodes.Select(x => x.RefKey).SingleAsync());
        Assert.Equal(card.Id, await db.OnecMatches.Select(x => x.LocalPositionId).SingleAsync());
    }
}
