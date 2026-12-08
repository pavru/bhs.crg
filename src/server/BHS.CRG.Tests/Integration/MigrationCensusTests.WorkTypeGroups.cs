using System.Text.Json;
using BHS.CRG.Application.Documents;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Objects;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace BHS.CRG.Tests.Integration;

public partial class MigrationCensusTests
{
    [Fact]
    public async Task WorkTypeGroups_MigratesExistingWorkTypeWithoutChangingIdOrVersion()
    {
        await using var db = await CreateDatabaseAsync("work_type_groups");
        var all = db.Database.GetMigrations().ToList();
        var index = all.FindIndex(m => m.EndsWith("_WorkTypeGroups", StringComparison.Ordinal));
        Assert.True(index > 0);
        await db.GetService<IMigrator>().MigrateAsync(all[index - 1]);
        var type = DocumentType.Create("Вид работы", CoreRecordTypes.WorkTypeCode, DocumentTypeKind.Composite,
            null, JsonDocument.Parse("""{"fields":[]}"""), TypeOwner.Core, TypeVisibility.Shared);
        db.DocumentTypes.Add(type);
        var original = DomainObject.Create(type.Id, "Монтаж", JsonDocument.Parse("""{"Код":"01"}"""), CatalogScope.System, null);
        db.DomainObjects.Add(original);
        await db.SaveChangesAsync();
        var version = original.Version;

        await db.Database.MigrateAsync();
        var after = await db.DomainObjects.AsNoTracking().SingleAsync(record => record.Id == original.Id);
        Assert.Equal(type.Id, after.CompositeTypeId);
        Assert.Equal("Монтаж", after.DisplayName);
        Assert.Equal(version, after.Version);
        Assert.False(await db.DomainObjects.AnyAsync(row => row.CompositeTypeId ==
            BHS.CRG.Domain.Catalog.ClassificationTrees.GroupTypeId));
        Assert.False(await db.WorkTypeGroupSets.AnyAsync());
        Assert.False(await db.WorkTypeGroupMemberships.AnyAsync());
    }
}
