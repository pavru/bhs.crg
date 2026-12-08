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
        var namesake = DocumentType.Create("\tГРУППА\u00a0", "CustomGroup", DocumentTypeKind.Composite,
            null, JsonDocument.Parse("""{"fields":[]}"""), TypeOwner.Core, TypeVisibility.Shared);
        var sameCode = DocumentType.Create("Старая классификация", "ГруппаКлассификации", DocumentTypeKind.Composite,
            null, JsonDocument.Parse("""{"fields":[]}"""), TypeOwner.Core, TypeVisibility.Shared);
        var legacyEnumId = Guid.NewGuid();
        const string legacyEnumCode = "CLASSIFICATION-TREE";
        db.DocumentTypes.Add(namesake);
        await db.SaveChangesAsync();
        await AssertBlockedAsync(namesake.Code);
        db.DocumentTypes.Remove(namesake);
        db.DocumentTypes.Add(sameCode);
        await db.SaveChangesAsync();
        await AssertBlockedAsync(sameCode.Code);
        db.DocumentTypes.Remove(sameCode);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO enum_types ("Id", "Name", "Code", "Values", "CreatedAt", "UpdatedAt")
            VALUES ({legacyEnumId}, 'Старое перечисление', {legacyEnumCode}, '[]'::jsonb, now(), now())
            """);
        await AssertBlockedAsync(legacyEnumCode);
        await db.Database.ExecuteSqlAsync($"""DELETE FROM enum_types WHERE "Id" = {legacyEnumId}""");

        async Task AssertBlockedAsync(string code)
        {
            var failure = await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync(all[index]));
            Assert.Contains($"«{code}»", failure.MessageText);
            Assert.Contains("прежней версии приложения", failure.Hint);
            Assert.DoesNotContain(all[index], await db.Database.GetAppliedMigrationsAsync());
            Assert.Equal(2, await db.Database.SqlQueryRaw<int>(
                """SELECT count(*)::int AS "Value" FROM nomenclature_groups""").SingleAsync());
            Assert.Equal(1, await db.Database.SqlQueryRaw<int>(
                """SELECT count(*)::int AS "Value" FROM work_type_groups""").SingleAsync());
            Assert.True(await db.WorkTypeGroupMemberships.AnyAsync());
            Assert.True(await db.NomenclatureGroupMemberships.AnyAsync());
        }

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
