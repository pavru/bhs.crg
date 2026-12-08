using System.Text.Json;
using BHS.CRG.Application.Documents;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Objects;
using BHS.CRG.Infrastructure.Onec;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Tests.Onec;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace BHS.CRG.Tests.Integration;

public partial class MigrationCensusTests
{
    [Fact]
    public async Task TypedClassificationGroups_OnlyResetsLegacyClassification()
    {
        await using var db = await CreateDatabaseAsync("typed_groups");
        var all = db.Database.GetMigrations().ToArray();
        var index = Array.FindIndex(all, migration => migration.EndsWith("_TypedClassificationGroups", StringComparison.Ordinal));
        var migrator = db.GetService<IMigrator>();
        Assert.True(index > 0);
        await migrator.MigrateAsync(all[index - 1]);

        var card = await OnecNomenclatureApiTests.SeedMatchCardAsync(db, "Кабель");
        var workType = DocumentType.Create("Вид работы", CoreRecordTypes.WorkTypeCode, DocumentTypeKind.Composite,
            null, JsonDocument.Parse("""{"fields":[]}"""), TypeOwner.Core, TypeVisibility.Shared);
        var unitType = DocumentType.Create("Единица измерения", CoreRecordTypes.UnitCode, DocumentTypeKind.Composite,
            null, JsonDocument.Parse("""{"fields":[]}"""), TypeOwner.Core, TypeVisibility.Shared);
        db.DocumentTypes.AddRange(workType, unitType);
        var work = DomainObject.Create(workType.Id, "Монтаж", JsonDocument.Parse("{}"), CatalogScope.System, null);
        var unit = DomainObject.Create(unitType.Id, "м", JsonDocument.Parse("{}"), CatalogScope.System, null);
        db.DomainObjects.AddRange(work, unit);
        var construction = Construction.Create("Стройка", Guid.NewGuid());
        db.Constructions.Add(construction);
        var item = WorkPlanItem.Create(work.Id, construction.Id, null, unit.Id);
        db.WorkPlanItems.Add(item);
        var source = Guid.NewGuid();
        var generation = Guid.NewGuid();
        var node = Guid.NewGuid();
        db.OnecSources.Add(new OnecSource { Id = source, Profile = "unf", CurrentGenerationId = generation });
        db.OnecGenerations.Add(new OnecGeneration { Id = generation, SourceId = source, PublishedAt = DateTimeOffset.UtcNow });
        db.OnecNodes.Add(new OnecNode { GenerationId = generation, RefKey = node });
        db.OnecMatches.Add(new OnecMatch
        {
            SourceId = source, RefKey = node, LocalPositionId = card.Id, Revision = Guid.NewGuid(),
            ChangedBy = Guid.NewGuid(), ChangedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
        var parent = Guid.NewGuid();
        var child = Guid.NewGuid();
        var workGroup = Guid.NewGuid();
        var version = Guid.NewGuid();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO nomenclature_groups ("Id", "Name", "ParentId", "Archived", "Version")
                VALUES ({parent}, 'Электрика', NULL, false, {version}), ({child}, 'Кабели', {parent}, false, {version});
            INSERT INTO work_type_groups ("Id", "Name", "ParentId", "Archived", "Version")
                VALUES ({workGroup}, 'Монтаж', NULL, false, {version});
            INSERT INTO nomenclature_group_sets ("PositionId", "Version") VALUES ({card.Id}, {version});
            INSERT INTO work_type_group_sets ("WorkTypeId", "Version") VALUES ({work.Id}, {version});
            INSERT INTO nomenclature_group_memberships ("PositionId", "GroupId") VALUES ({card.Id}, {child});
            INSERT INTO work_type_group_memberships ("WorkTypeId", "GroupId") VALUES ({work.Id}, {workGroup});
            """);
        await db.Database.MigrateAsync();
        Assert.False(await db.NomenclatureGroupSets.AnyAsync());
        Assert.False(await db.NomenclatureGroupMemberships.AnyAsync());
        Assert.False(await db.WorkTypeGroupSets.AnyAsync());
        Assert.False(await db.WorkTypeGroupMemberships.AnyAsync());
        Assert.Equal(card.Version, (await db.DomainObjects.AsNoTracking().SingleAsync(x => x.Id == card.Id)).Version);
        Assert.True(await db.DomainObjects.AnyAsync(x => x.Id == work.Id && x.DisplayName == "Монтаж"));
        Assert.Equal(work.Id, (await db.WorkPlanItems.AsNoTracking().SingleAsync(entry => entry.Id == item.Id)).WorkTypeId);
        Assert.Equal(card.Id, await db.OnecMatches.Select(match => match.LocalPositionId).SingleAsync());

        var type = DocumentType.Restore(ClassificationTrees.GroupTypeId, "Группа", ClassificationTrees.GroupTypeCode,
            DocumentTypeKind.Composite, null, ModuleTypeProjectionHandler.ClassificationSchema(), JsonDocument.Parse("[]"),
            false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, editLevel: SchemaEditLevel.Closed);
        db.DocumentTypes.Add(type);
        var group = ClassificationGroupRows.Create(ClassificationTrees.Nomenclature, "Кабели", null);
        db.DomainObjects.Add(group);
        db.NomenclatureGroupSets.Add(NomenclatureGroupSet.Create(card.Id));
        db.NomenclatureGroupMemberships.Add(NomenclatureGroupMembership.Create(card.Id, group.Id));
        await db.SaveChangesAsync();

        var refusal = await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync(all[index - 1]));
        Assert.Contains("Обратная миграция заполненной", refusal.MessageText);
        Assert.True(await db.NomenclatureGroupMemberships.AnyAsync(pair => pair.GroupId == group.Id));
    }
}
