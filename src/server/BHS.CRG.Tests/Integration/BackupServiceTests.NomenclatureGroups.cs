using System.Text.Json;
using BHS.CRG.Application.Backup;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public partial class BackupServiceTests
{
    [Fact]
    public async Task BackupManifest_CustomTreeRestoresGroupsAndPreservesLocalLabels()
    {
        await ClassificationSeed.ProjectAsync(fixture);
        var root = ClassificationGroupRows.Create("equipment", "Оборудование", null);
        var child = ClassificationGroupRows.Create("equipment", "Кабели", root.Id);
        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var definition = await db.EnumTypes.SingleAsync();
            definition.Update(definition.Name, definition.Code, definition.Description,
                ClassificationTrees.OptionsJson([.. ClassificationTrees.SystemOptions,
                    new("equipment", "Оборудование"), new("empty", "Пустое дерево")]));
            db.DomainObjects.AddRange(root, child);
            await db.SaveChangesAsync();
            await ClassificationGroupRows.ArchiveAsync(db, child, default);
        }

        var full = (await ExportTestManifestAsync(BackupScope.Full)).Deserialize<BackupManifest>()!;
        var configuration = (await ExportTestManifestAsync(BackupScope.Configuration)).Deserialize<BackupManifest>()!;
        Assert.DoesNotContain(configuration.CommonDataEntries, entry => entry.CompositeTypeId == ClassificationTrees.GroupTypeId);
        Assert.Contains(configuration.EnumTypes!, item => item.Id == ClassificationTrees.EnumId);

        await fixture.ResetDatabaseAsync();
        await ClassificationSeed.ProjectAsync(fixture);
        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var definition = await db.EnumTypes.SingleAsync();
            definition.Update(definition.Name, definition.Code, definition.Description,
                ClassificationTrees.OptionsJson([.. ClassificationTrees.SystemOptions, new("equipment", "Приборы")]));
            await db.SaveChangesAsync();
        }

        var report = await ImportManifestZipAsync(full with { NomenclatureGroups = null, WorkTypeGroups = null });
        Assert.True(report.Success, string.Join("\n", report.Warnings));
        using var target = fixture.Services.CreateScope();
        var restored = target.ServiceProvider.GetRequiredService<AppDbContext>();
        var local = ClassificationTreeEnum.ReadValidatedOptions(await restored.EnumTypes.SingleAsync());
        Assert.Contains(new ClassificationTrees.Option("equipment", "Приборы"), local);
        Assert.Contains(new ClassificationTrees.Option("empty", "Пустое дерево"), local);
        var archived = (await restored.DomainObjects.AsNoTracking().SingleAsync(entry => entry.Id == child.Id));
        Assert.True(archived.IsArchived);
        Assert.Equal(root.Id, ClassificationTrees.ParentId(archived));

        var changedTree = full with { CommonDataEntries = [.. full.CommonDataEntries.Select(entry => entry.Id == root.Id
            ? entry with { Data = ClassificationTrees.GroupData("empty", null).RootElement.Clone() } : entry)] };
        Assert.False((await ImportManifestZipAsync(changedTree)).Success);
        Assert.Equal("equipment", ClassificationTrees.GroupTree((await restored.DomainObjects.FindAsync(root.Id))!));

        var unregistered = full with { CommonDataEntries = [.. full.CommonDataEntries,
            full.CommonDataEntries.Single(entry => entry.Id == root.Id) with
            {
                Id = Guid.NewGuid(),
                Data = ClassificationTrees.GroupData("unknown", null).RootElement.Clone(),
            }] };
        Assert.False((await ImportManifestZipAsync(unregistered)).Success);
        Assert.Equal(2, await restored.InTree("equipment").CountAsync());
    }

    [Fact]
    public async Task BackupManifest_NomenclatureGroups_RestoresHistoricalPairsAndRejectsBrokenTree()
    {
        await ClassificationSeed.ProjectAsync(fixture);
        var seed = new WorkTypeSeed(fixture);
        var formerType = await seed.TypeAsync("FormerNomenclaturePosition", "Прежний тип номенклатуры");
        var card = await seed.RecordAsync(formerType.Id, "Сохранённая позиция");
        await seed.ArchiveAsync(card.Id);
        var root = ClassificationGroupRows.Create(ClassificationTrees.Nomenclature, "Электромонтаж", null);
        var first = ClassificationGroupRows.Create(ClassificationTrees.Nomenclature, "Крепёж", root.Id);
        var second = ClassificationGroupRows.Create(ClassificationTrees.Nomenclature, "Запас", null);
        var archived = ClassificationGroupRows.Create(ClassificationTrees.Nomenclature, "Старая группа", root.Id);
        var set = NomenclatureGroupSet.Create(card.Id);
        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.DomainObjects.AddRange(root, first, second, archived);
            db.NomenclatureGroupSets.Add(set);
            db.NomenclatureGroupMemberships.AddRange(
                NomenclatureGroupMembership.Create(card.Id, first.Id),
                NomenclatureGroupMembership.Create(card.Id, second.Id));
            await db.SaveChangesAsync();
            await ClassificationGroupRows.ArchiveAsync(db, archived, default);
        }

        var config = await ExportTestManifestAsync(BackupScope.Configuration);
        Assert.False(config.TryGetProperty(nameof(BackupManifest.NomenclatureGroups), out _));
        var full = (await ExportTestManifestAsync(BackupScope.Full)).Deserialize<BackupManifest>()!;
        var saved = Assert.IsType<BackupNomenclatureGroups>(full.NomenclatureGroups);
        Assert.Equal(2, saved.Memberships.Length);
        Assert.False((await ImportManifestZipAsync(full with { NomenclatureGroups = null })).Success);

        await fixture.ResetDatabaseAsync();
        var report = await ImportManifestZipAsync(full);
        Assert.True(report.Success, string.Join("\n", report.Warnings));
        Assert.True((await ImportManifestZipAsync(full)).Success);
        var broken = full with { CommonDataEntries = [.. full.CommonDataEntries.Select(entry => entry.Id == root.Id
            ? entry with { Data = ClassificationTrees.GroupData(ClassificationTrees.Nomenclature, first.Id).RootElement.Clone() } : entry)] };
        Assert.False((await ImportManifestZipAsync(broken)).Success);

        using var target = fixture.Services.CreateScope();
        var restored = target.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.True((await restored.DomainObjects.FindAsync(card.Id))!.IsArchived);
        Assert.Equal(root.Id, ClassificationTrees.ParentId((await restored.DomainObjects.FindAsync(first.Id))!));
        Assert.True((await restored.DomainObjects.FindAsync(archived.Id))!.IsArchived);
        Assert.NotEqual(set.Version, (await restored.NomenclatureGroupSets.FindAsync(card.Id))!.Version);
        Assert.Equal(new[] { first.Id, second.Id }.Order(), (await restored.NomenclatureGroupMemberships
            .Where(item => item.PositionId == card.Id).Select(item => item.GroupId).ToArrayAsync()).Order());
    }
}
