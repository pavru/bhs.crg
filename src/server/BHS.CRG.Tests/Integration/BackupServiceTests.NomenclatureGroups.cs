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
    public async Task BackupManifest_NomenclatureGroups_RestoresHistoricalPairsAndRejectsBrokenTree()
    {
        var seed = new WorkTypeSeed(fixture);
        var formerType = await seed.TypeAsync("FormerNomenclaturePosition", "Прежний тип номенклатуры");
        var card = await seed.RecordAsync(formerType.Id, "Сохранённая позиция");
        await seed.ArchiveAsync(card.Id);
        var root = NomenclatureGroup.Create("Электромонтаж", null);
        var first = NomenclatureGroup.Create("Крепёж", root.Id);
        var second = NomenclatureGroup.Create("Запас", null);
        var archived = NomenclatureGroup.Create("Старая группа", root.Id);
        archived.Archive();
        var set = NomenclatureGroupSet.Create(card.Id);
        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.NomenclatureGroups.AddRange(root, first, second, archived);
            db.NomenclatureGroupSets.Add(set);
            db.NomenclatureGroupMemberships.AddRange(
                NomenclatureGroupMembership.Create(card.Id, first.Id),
                NomenclatureGroupMembership.Create(card.Id, second.Id));
            await db.SaveChangesAsync();
        }

        var config = await ExportTestManifestAsync(BackupScope.Configuration);
        Assert.False(config.TryGetProperty(nameof(BackupManifest.NomenclatureGroups), out _));
        var full = (await ExportTestManifestAsync(BackupScope.Full)).Deserialize<BackupManifest>()!;
        var saved = Assert.IsType<BackupNomenclatureGroups>(full.NomenclatureGroups);
        Assert.Equal(2, saved.Memberships.Length);
        Assert.True((await ImportManifestZipAsync(full with { NomenclatureGroups = null })).Success);

        await fixture.ResetDatabaseAsync();
        var report = await ImportManifestZipAsync(full);
        Assert.True(report.Success, string.Join("\n", report.Warnings));
        Assert.True((await ImportManifestZipAsync(full)).Success);
        var broken = saved with { Groups = [.. saved.Groups.Select(group =>
            group.Id == root.Id ? group with { ParentId = first.Id } : group)] };
        Assert.False((await ImportManifestZipAsync(full with { NomenclatureGroups = broken })).Success);

        using var target = fixture.Services.CreateScope();
        var restored = target.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.True((await restored.DomainObjects.FindAsync(card.Id))!.IsArchived);
        Assert.Equal(root.Id, (await restored.NomenclatureGroups.FindAsync(first.Id))!.ParentId);
        Assert.True((await restored.NomenclatureGroups.FindAsync(archived.Id))!.Archived);
        Assert.NotEqual(set.Version, (await restored.NomenclatureGroupSets.FindAsync(card.Id))!.Version);
        Assert.Equal(new[] { first.Id, second.Id }.Order(), (await restored.NomenclatureGroupMemberships
            .Where(item => item.PositionId == card.Id).Select(item => item.GroupId).ToArrayAsync()).Order());
    }
}
