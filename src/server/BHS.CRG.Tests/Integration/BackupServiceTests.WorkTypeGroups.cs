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
    public async Task BackupManifest_WorkTypeGroups_RestoresPathsAndAssignmentsWithOriginalIds()
    {
        var seed = new WorkTypeSeed(fixture);
        var (unitType, workType) = await seed.ClassifierAsync();
        var unit = await seed.RecordAsync(unitType.Id, "м");
        var card = await seed.RecordAsync(workType.Id, "Монтаж", WorkTypeSeed.WorkTypeData("01", "Монтаж", unit));
        var root = WorkTypeGroup.Create("Стройка", null);
        var first = WorkTypeGroup.Create("Монтаж", root.Id);
        var second = WorkTypeGroup.Create("Другие работы", null);
        var archived = WorkTypeGroup.Create("Старое", root.Id);
        archived.Archive();
        var assignments = WorkTypeGroupSet.Create(card.Id);
        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.WorkTypeGroups.AddRange(root, first, second, archived);
            db.WorkTypeGroupSets.Add(assignments);
            db.WorkTypeGroupMemberships.AddRange(
                WorkTypeGroupMembership.Create(card.Id, first.Id), WorkTypeGroupMembership.Create(card.Id, second.Id));
            await db.SaveChangesAsync();
        }

        var config = await ExportTestManifestAsync(BackupScope.Configuration);
        Assert.False(config.TryGetProperty(nameof(BackupManifest.WorkTypeGroups), out _));
        var full = (await ExportTestManifestAsync(BackupScope.Full)).Deserialize<BackupManifest>()!;
        var saved = Assert.IsType<BackupWorkTypeGroups>(full.WorkTypeGroups);
        Assert.Equal(4, saved.Groups.Length);
        Assert.Equal(2, saved.Memberships.Length);

        // Старая полная копия и конфигурационная оставляют уже заведённую классификацию.
        Assert.True((await ImportManifestZipAsync(full with { WorkTypeGroups = null })).Success);
        Assert.True((await ImportManifestZipAsync(config.Deserialize<BackupManifest>()!)).Success);
        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Equal(2, await db.WorkTypeGroupMemberships.CountAsync());
            Assert.Equal(root.Version, (await db.WorkTypeGroups.FindAsync(root.Id))!.Version);
        }

        await fixture.ResetDatabaseAsync();
        var report = await ImportManifestZipAsync(full);
        Assert.True(report.Success, string.Join("\n", report.Warnings));
        using var target = fixture.Services.CreateScope();
        var restored = target.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.NotNull(await restored.DomainObjects.FindAsync(card.Id));
        Assert.Equal(root.Id, (await restored.WorkTypeGroups.FindAsync(first.Id))!.ParentId);
        Assert.True((await restored.WorkTypeGroups.FindAsync(archived.Id))!.Archived);
        Assert.NotEqual(root.Version, (await restored.WorkTypeGroups.FindAsync(root.Id))!.Version);
        Assert.NotEqual(assignments.Version, (await restored.WorkTypeGroupSets.FindAsync(card.Id))!.Version);
        Assert.Equal(new[] { first.Id, second.Id }.Order(), (await restored.WorkTypeGroupMemberships
            .Where(item => item.WorkTypeId == card.Id).Select(item => item.GroupId).ToArrayAsync()).Order());

        var invalid = saved with { Groups = [new(root.Id, root.Name, first.Id, false), new(first.Id, first.Name, root.Id, false)] };
        Assert.False((await ImportManifestZipAsync(full with { WorkTypeGroups = invalid })).Success);
        Assert.Equal(4, await restored.WorkTypeGroups.CountAsync());
        Assert.True((await ImportManifestZipAsync(full with { WorkTypeGroups = new([], [], []) })).Success);
        Assert.Empty(await restored.WorkTypeGroups.AsNoTracking().ToListAsync());
        Assert.True(await restored.DomainObjects.AnyAsync(entry => entry.Id == card.Id));
    }
}
