using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Application.Backup;
using BHS.CRG.Application.Documents;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public partial class BackupServiceTests
{
    [Fact]
    public async Task BackupManifest_WorkTypeGroups_RestoresPathsAndAssignmentsWithOriginalIds()
    {
        await ClassificationSeed.ProjectAsync(fixture);
        var seed = new WorkTypeSeed(fixture);
        var (unitType, workType) = await seed.ClassifierAsync();
        var unit = await seed.RecordAsync(unitType.Id, "м");
        var card = await seed.RecordAsync(workType.Id, "Монтаж", WorkTypeSeed.WorkTypeData("01", "Монтаж", unit));
        var root = ClassificationGroupRows.Create(ClassificationTrees.WorkType, "Стройка", null);
        var first = ClassificationGroupRows.Create(ClassificationTrees.WorkType, "Монтаж", root.Id);
        var second = ClassificationGroupRows.Create(ClassificationTrees.WorkType, "Другие работы", null);
        var archived = ClassificationGroupRows.Create(ClassificationTrees.WorkType, "Старое", root.Id);
        var assignments = WorkTypeGroupSet.Create(card.Id);
        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.DomainObjects.AddRange(root, first, second, archived);
            db.WorkTypeGroupSets.Add(assignments);
            db.WorkTypeGroupMemberships.AddRange(
                WorkTypeGroupMembership.Create(card.Id, first.Id), WorkTypeGroupMembership.Create(card.Id, second.Id));
            await db.SaveChangesAsync();
            await ClassificationGroupRows.ArchiveAsync(db, archived, default);
        }

        var config = await ExportTestManifestAsync(BackupScope.Configuration);
        Assert.False(config.TryGetProperty(nameof(BackupManifest.WorkTypeGroups), out _));
        var full = (await ExportTestManifestAsync(BackupScope.Full)).Deserialize<BackupManifest>()!;
        var saved = Assert.IsType<BackupWorkTypeGroups>(full.WorkTypeGroups);
        Assert.Empty(saved.Groups);
        Assert.Equal(4, full.CommonDataEntries.Count(entry => entry.CompositeTypeId == ClassificationTrees.GroupTypeId));
        Assert.Equal(2, saved.Memberships.Length);

        // Старая полная копия и конфигурационная оставляют уже заведённую классификацию.
        Assert.False((await ImportManifestZipAsync(full with { WorkTypeGroups = null })).Success);
        Assert.True((await ImportManifestZipAsync(config.Deserialize<BackupManifest>()!)).Success);
        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Equal(2, await db.WorkTypeGroupMemberships.CountAsync());
            Assert.Equal(root.Version, (await db.DomainObjects.FindAsync(root.Id))!.Version);
        }

        await fixture.ResetDatabaseAsync();
        var report = await ImportManifestZipAsync(full);
        Assert.True(report.Success, string.Join("\n", report.Warnings));
        using var target = fixture.Services.CreateScope();
        var restored = target.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.NotNull(await restored.DomainObjects.FindAsync(card.Id));
        Assert.Equal(root.Id, ClassificationTrees.ParentId((await restored.DomainObjects.FindAsync(first.Id))!));
        Assert.True((await restored.DomainObjects.FindAsync(archived.Id))!.IsArchived);
        Assert.NotEqual(root.Version, (await restored.DomainObjects.FindAsync(root.Id))!.Version);
        Assert.NotEqual(assignments.Version, (await restored.WorkTypeGroupSets.FindAsync(card.Id))!.Version);
        Assert.Equal(new[] { first.Id, second.Id }.Order(), (await restored.WorkTypeGroupMemberships
            .Where(item => item.WorkTypeId == card.Id).Select(item => item.GroupId).ToArrayAsync()).Order());

        var invalid = full with { CommonDataEntries = [.. full.CommonDataEntries.Select(entry => entry.Id == root.Id
            ? entry with { Data = ClassificationTrees.GroupData(ClassificationTrees.WorkType, first.Id).RootElement.Clone() } : entry)] };
        Assert.False((await ImportManifestZipAsync(invalid)).Success);
        Assert.Equal(4, await restored.InTree(ClassificationTrees.WorkType).CountAsync());
        var later = ClassificationGroupRows.Create(ClassificationTrees.WorkType, "Поздняя группа", root.Id);
        restored.DomainObjects.Add(later);
        restored.WorkTypeGroupMemberships.Add(WorkTypeGroupMembership.Create(card.Id, later.Id));
        await restored.SaveChangesAsync();
        await restored.WorkTypeGroupMemberships
            .Where(item => item.WorkTypeId == card.Id && item.GroupId == first.Id).ExecuteDeleteAsync();

        Assert.True((await ImportManifestZipAsync(full with { WorkTypeGroups = new([], [], [], Format: saved.Format) })).Success);
        Assert.Equal(5, await restored.InTree(ClassificationTrees.WorkType).CountAsync());
        Assert.Equal(2, await restored.WorkTypeGroupMemberships.CountAsync());
        Assert.True((await ImportManifestZipAsync(full)).Success);
        Assert.Equal(5, await restored.InTree(ClassificationTrees.WorkType).CountAsync());
        Assert.Equal(new[] { first.Id, second.Id, later.Id }.Order(), (await restored.WorkTypeGroupMemberships
            .Where(item => item.WorkTypeId == card.Id).Select(item => item.GroupId).ToArrayAsync()).Order());
        Assert.True(await restored.DomainObjects.AnyAsync(entry => entry.Id == card.Id));
    }

    [Fact]
    public async Task BackupManifest_WorkTypeGroups_PreservesAssignmentsOfAnEmployeeStillInTheWorkBranch()
    {
        await ClassificationSeed.ProjectAsync(fixture);
        var seed = new WorkTypeSeed(fixture);
        var (_, workType) = await seed.ClassifierAsync();
        var person = await seed.TypeAsync(CoreRecordTypes.PersonCode, "Персона", parentId: workType.Id);
        var formerlyWork = await seed.TypeAsync("Работник", "Работник", parentId: person.Id);
        var card = await seed.RecordAsync(formerlyWork.Id, "Работник");
        var group = ClassificationGroupRows.Create(ClassificationTrees.WorkType, "Монтаж", null);
        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.DomainObjects.Add(group);
            db.WorkTypeGroupSets.Add(WorkTypeGroupSet.Create(card.Id));
            db.WorkTypeGroupMemberships.Add(WorkTypeGroupMembership.Create(card.Id, group.Id));
            await db.SaveChangesAsync();
        }

        using var configurator = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesEdit);
        using var rename = await configurator.PutAsJsonAsync($"/api/document-types/{formerlyWork.Id}",
            new { code = CoreRecordTypes.EmployeeCode, name = "Сотрудник", parentId = person.Id });
        rename.EnsureSuccessStatusCode();
        var full = (await ExportTestManifestAsync(BackupScope.Full)).Deserialize<BackupManifest>()!;
        var saved = Assert.IsType<BackupWorkTypeGroups>(full.WorkTypeGroups);
        Assert.Equal(card.Id, Assert.Single(saved.Sets).WorkTypeId);
        Assert.Equal(new BackupWorkTypeGroupMembership(card.Id, group.Id), Assert.Single(saved.Memberships));

        await fixture.ResetDatabaseAsync();
        var restored = await ImportManifestZipAsync(full);
        Assert.True(restored.Success, string.Join("\n", restored.Warnings));
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.CatalogRead, CorePermissions.WorkTypesEdit);
        const string types = "/api/work-types";
        var path = $"{types}/{card.Id}/groups";
        var assignment = await editor.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal(group.Id, Assert.Single(assignment.GetProperty("groupIds").EnumerateArray()).GetGuid());
        var groups = (await editor.GetFromJsonAsync<JsonElement[]>($"{types}/groups"))!;
        editor.DefaultRequestHeaders.TryAddWithoutValidation("If-Match", Assert.Single(groups).GetProperty("version").GetString());
        using var blocked = await editor.PostAsync($"{types}/groups/{group.Id}/archive", null);
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        editor.DefaultRequestHeaders.Remove("If-Match");
        editor.DefaultRequestHeaders.TryAddWithoutValidation("If-Match", assignment.GetProperty("version").GetString());
        using var cleared = await editor.PutAsJsonAsync(path, new { groupIds = Array.Empty<Guid>() });
        cleared.EnsureSuccessStatusCode();
        editor.DefaultRequestHeaders.Remove("If-Match");
        editor.DefaultRequestHeaders.TryAddWithoutValidation("If-Match", Assert.Single(groups).GetProperty("version").GetString());
        using var archived = await editor.PostAsync($"{types}/groups/{group.Id}/archive", null);
        archived.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task BackupManifest_WorkTypeGroups_RestoresAfterSubtypeLeavesClassifier()
    {
        await ClassificationSeed.ProjectAsync(fixture);
        var seed = new WorkTypeSeed(fixture);
        var (unitType, workType) = await seed.ClassifierAsync();
        var unit = await seed.RecordAsync(unitType.Id, "м");
        var subtype = await seed.TypeAsync("ВидРаботыОсобый", "Особый вид работы", parentId: workType.Id);
        var card = await seed.RecordAsync(subtype.Id, "Монтаж", WorkTypeSeed.WorkTypeData("01", "Монтаж", unit));
        var group = ClassificationGroupRows.Create(ClassificationTrees.WorkType, "Монтаж", null);
        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.DomainObjects.Add(group);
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
        Assert.True(await restored.DomainObjects.AnyAsync(entry => entry.Id == group.Id));
        Assert.Empty(await restored.WorkTypeGroupSets.ToArrayAsync());
        Assert.Empty(await restored.WorkTypeGroupMemberships.ToArrayAsync());
    }
}
