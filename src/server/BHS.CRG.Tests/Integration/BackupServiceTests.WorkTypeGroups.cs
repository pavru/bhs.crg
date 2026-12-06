using System.Text.Json;
using BHS.CRG.Application.Backup;
using BHS.CRG.Application.Documents;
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
        var later = WorkTypeGroup.Create("Поздняя группа", root.Id);
        restored.WorkTypeGroups.Add(later);
        restored.WorkTypeGroupMemberships.Add(WorkTypeGroupMembership.Create(card.Id, later.Id));
        await restored.SaveChangesAsync();
        await restored.WorkTypeGroupMemberships
            .Where(item => item.WorkTypeId == card.Id && item.GroupId == first.Id).ExecuteDeleteAsync();

        Assert.True((await ImportManifestZipAsync(full with { WorkTypeGroups = new([], [], []) })).Success);
        Assert.Equal(5, await restored.WorkTypeGroups.CountAsync());
        Assert.Equal(2, await restored.WorkTypeGroupMemberships.CountAsync());
        Assert.True((await ImportManifestZipAsync(full)).Success);
        Assert.Equal(5, await restored.WorkTypeGroups.CountAsync());
        Assert.Equal(new[] { first.Id, second.Id, later.Id }.Order(), (await restored.WorkTypeGroupMemberships
            .Where(item => item.WorkTypeId == card.Id).Select(item => item.GroupId).ToArrayAsync()).Order());
        Assert.True(await restored.DomainObjects.AnyAsync(entry => entry.Id == card.Id));
    }

    [Fact]
    public async Task BackupManifest_WorkTypeGroups_RestoresAfterSubtypeLeavesClassifier()
    {
        var seed = new WorkTypeSeed(fixture);
        var (unitType, workType) = await seed.ClassifierAsync();
        var unit = await seed.RecordAsync(unitType.Id, "м");
        var subtype = await seed.TypeAsync("ВидРаботыОсобый", "Особый вид работы", parentId: workType.Id);
        var card = await seed.RecordAsync(subtype.Id, "Монтаж", WorkTypeSeed.WorkTypeData("01", "Монтаж", unit));
        var group = WorkTypeGroup.Create("Монтаж", null);
        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.WorkTypeGroups.Add(group);
            db.WorkTypeGroupSets.Add(WorkTypeGroupSet.Create(card.Id));
            await db.SaveChangesAsync();
        }

        await seed.SendAsync(new UpdateDocumentTypeCommand(subtype.Id, subtype.Name, subtype.Code, ParentId: null));
        var full = (await ExportTestManifestAsync(BackupScope.Full)).Deserialize<BackupManifest>()!;
        var groups = Assert.IsType<BackupWorkTypeGroups>(full.WorkTypeGroups);
        Assert.Empty(groups.Sets);
        Assert.Empty(groups.Memberships);

        await fixture.ResetDatabaseAsync();
        Assert.True((await ImportManifestZipAsync(full)).Success);
        // Ранее экспорт мог включить оставшийся пустой набор и членства уже выведенной карточки.
        var legacy = groups with
        {
            Sets = [new(card.Id)],
            Memberships = [new(card.Id, group.Id)],
        };
        var report = await ImportManifestZipAsync(full with { WorkTypeGroups = legacy });
        Assert.True(report.Success, string.Join("\n", report.Warnings));
        Assert.Contains(report.Warnings, warning => warning.Contains("выведены из справочника видов работ"));
        using var target = fixture.Services.CreateScope();
        var restored = target.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.True(await restored.DomainObjects.AnyAsync(entry => entry.Id == card.Id));
        Assert.True(await restored.WorkTypeGroups.AnyAsync(entry => entry.Id == group.Id));
        Assert.Empty(await restored.WorkTypeGroupSets.ToArrayAsync());
        Assert.Empty(await restored.WorkTypeGroupMemberships.ToArrayAsync());
    }
}
