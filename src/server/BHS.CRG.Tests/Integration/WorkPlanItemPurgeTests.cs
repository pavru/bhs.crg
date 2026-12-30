using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Application.Activity;
using BHS.CRG.Application.Documents;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Modules;
using BHS.CRG.Modules.Plan;
using BHS.CRG.Modules.Ports;
using BHS.CRG.Modules.Work.Data;
using BHS.CRG.Tests.Plan;
using BHS.CRG.Tests.Support;
using BHS.CRG.Tests.Work;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public sealed class WorkPlanItemPurgeTests(WorkPlanItemPurgeHost host) : IClassFixture<WorkPlanItemPurgeHost>
{
    [Fact]
    public async Task График_выключенного_Plan_позиции_двух_строек_и_обычное_удаление_вида()
    {
        var world = new ReportWorld(host);
        await world.SeedAsync(directory: false);
        using var planner = await GrantedSignIn.WithPermissionsAsync(host, PlanModule.ScheduleRead, PlanModule.ScheduleEdit);
        var schedule = await ScheduleFactScenario.BuildAsync(planner, world.SiteA);
        await ScheduleFactScenario.AddWorkAsync(planner, schedule, world.WorkType);
        var held = Assert.Single(await ItemsAsync(world.WorkType));
        var free = await AddItemAsync(world.WorkType, world.SiteB, world.Unit);
        using var off = host.WithoutPlanAndWork();
        Assert.False(off.Services.GetRequiredService<ModuleRegistry>().IsEnabled("plan"));
        using var admin = await GrantedSignIn.WithPermissionsAsync(off, CorePermissions.CatalogPurge, CorePermissions.WorkTypesEdit);
        var work = (await new WorkTypeSeed(host).SendAsync(new GetCommonDataEntryQuery(world.WorkType)))!;
        var url = $"/api/work-types/{work.Id}";

        using var editor = await GrantedSignIn.WithPermissionsAsync(off, CorePermissions.WorkTypesEdit);
        var denied = await ConflictAsync(ReportWorld.DeleteAsync(editor, url, work.Version));
        Assert.Contains(CorePermissions.CatalogPurge, denied.GetProperty("error").GetString());
        Assert.Equal(JsonValueKind.Null, denied.GetProperty("planItemsPurge").ValueKind);
        Assert.Equal(HttpStatusCode.Forbidden, (await PurgeAsync(editor, work.Id, 2)).StatusCode);

        var refusal = await ConflictAsync(ReportWorld.DeleteAsync(admin, url, work.Version));
        var offer = refusal.GetProperty("planItemsPurge");
        AssertCounts(offer, planItems: 2, constructions: 2, references: 1);
        var holder = Assert.Single(offer.GetProperty("holders").EnumerateArray());
        Assert.Contains("Планирование", holder.GetProperty("owner").GetString());
        Assert.True(holder.GetProperty("traceable").GetBoolean());

        var another = await AddItemAsync(world.WorkType, world.SiteA, world.Unit,
            (await new WorkTypeSeed(host).SendAsync(new CreateSectionCommand(world.SiteA, "Дополнительный раздел"))).Id);
        var stale = await ConflictAsync(PurgeAsync(admin, work.Id, 2));
        AssertCounts(stale.GetProperty("planItemsPurge"), planItems: 3, constructions: 2, references: 1);
        Assert.Equal(3, (await ItemsAsync(work.Id)).Count);
        Assert.Empty(await AuditAsync(work.Id));

        using var removed = await PurgeAsync(admin, work.Id, 3);
        Assert.Equal(HttpStatusCode.OK, removed.StatusCode);
        AssertCounts(await ReportWorld.JsonAsync(removed), planItems: 3, constructions: 2, references: 1);
        Assert.Empty(await ItemsAsync(work.Id));
        Assert.Null(await ItemAsync(free));
        Assert.Null(await ItemAsync(another));
        using var scope = host.Services.CreateScope();
        var missing = await scope.ServiceProvider.GetRequiredService<IModuleReferenceTargets>()
            .NotPresentAsync(PlanModule.ModuleCode, includeArchived: false);
        var lost = Assert.Single(missing.Lost, row => row.TargetId == held.Id);
        Assert.Equal("schedule_works", lost.Table);
        Assert.Equal("plan_item_id", lost.Column);
        Assert.Equal(1, lost.Rows);
        var written = Assert.Single(await AuditAsync(work.Id));
        Assert.Contains("Прокладка кабеля", written.TargetLabel);
        Assert.Contains("plan.schedule_works.plan_item_id", written.Before);
        Assert.Contains("потеряно ссылок: 1", written.After);
        Assert.Contains("удалено позиций: 3", written.After);
        Assert.Equal(HttpStatusCode.NoContent, (await ReportWorld.DeleteAsync(admin, url, work.Version)).StatusCode);
        Assert.Null(await new WorkTypeSeed(host).SendAsync(new GetCommonDataEntryQuery(work.Id)));
    }

    [Fact]
    public async Task Включённый_Work_блокирует_все_позиции_и_сохраняет_реальные_ссылки()
    {
        var world = new ReportWorld(host);
        await world.SeedAsync();
        var (_, installer) = await world.InstallerAsync("Монтажник Plan-30");
        using (installer)
            await CrewWorld.CreateAsync(installer, world.Draft(Guid.NewGuid(), world.SiteA));
        var held = Assert.Single(await ItemsAsync(world.WorkType));
        var free = await AddItemAsync(world.WorkType, world.SiteB, world.Unit);
        using var admin = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.CatalogPurge, CorePermissions.WorkTypesEdit);
        var work = (await new WorkTypeSeed(host).SendAsync(new GetCommonDataEntryQuery(world.WorkType)))!;
        var offer = await ConflictAsync(ReportWorld.DeleteAsync(admin, $"/api/work-types/{work.Id}", work.Version));
        var blocked = await ConflictAsync(PurgeAsync(admin, work.Id, 2));
        foreach (var body in new[] { offer, blocked })
        {
            Assert.Equal(JsonValueKind.Null, body.GetProperty("planItemsPurge").ValueKind);
            Assert.Contains("Учёт работ", body.GetProperty("error").GetString());
        }
        Assert.NotNull(await ItemAsync(held.Id));
        Assert.NotNull(await ItemAsync(free));
        Assert.Empty(await AuditAsync(work.Id));
        using var scope = host.Services.CreateScope();
        Assert.True(await scope.ServiceProvider.GetRequiredService<WorkDbContext>().Set<ReportLine>()
            .AnyAsync(row => row.WorkPlanItemId == held.Id));

        using var off = host.WithoutPlanAndWork();
        using var offAdmin = await GrantedSignIn.WithPermissionsAsync(off, CorePermissions.CatalogPurge, CorePermissions.WorkTypesEdit);
        using var removed = await PurgeAsync(offAdmin, work.Id, 2);
        Assert.Equal(HttpStatusCode.OK, removed.StatusCode);
        AssertCounts(await ReportWorld.JsonAsync(removed), planItems: 2, constructions: 2, references: 1);
        var direct = await ConflictAsync(ReportWorld.DeleteAsync(offAdmin, $"/api/work-types/{work.Id}", work.Version));
        Assert.Equal(JsonValueKind.Null, direct.GetProperty("planItemsPurge").ValueKind);
        Assert.Contains("Учёт работ", direct.GetProperty("error").GetString());
        Assert.True(direct.GetProperty("purge").GetProperty("allowed").GetBoolean());
    }

    [Fact]
    public async Task У_единицы_можно_удалить_позицию_без_держателей_а_затем_саму_единицу()
    {
        var world = new ReportWorld(host);
        await world.SeedAsync(directory: false);
        var seed = new WorkTypeSeed(host);
        var metre = (await seed.SendAsync(new GetCommonDataEntryQuery(world.Unit)))!;
        var unit = await seed.RecordAsync(metre.CompositeTypeId, "Условная единица");
        var item = await AddItemAsync(world.WorkType, world.SiteA, unit.Id);
        using var admin = await GrantedSignIn.WithPermissionsAsync(host,
            CorePermissions.CatalogPurge, CorePermissions.CatalogEdit, CorePermissions.UnitsEdit);

        var blocked = await ConflictAsync(admin.DeleteAsync($"/api/common-data/{unit.Id}"));
        AssertCounts(blocked.GetProperty("planItemsPurge"), planItems: 1, constructions: 1, references: 0);
        using var removed = await PurgeAsync(admin, unit.Id, 1);
        Assert.Equal(HttpStatusCode.OK, removed.StatusCode);
        AssertCounts(await ReportWorld.JsonAsync(removed), planItems: 1, constructions: 1, references: 0);
        Assert.Null(await ItemAsync(item));
        Assert.NotNull(await seed.SendAsync(new GetCommonDataEntryQuery(unit.Id)));
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/common-data/{unit.Id}")).StatusCode);
    }

    [Fact]
    public async Task Непрочитанная_колонка_останавливает_удаление_целиком()
    {
        var world = new ReportWorld(host);
        await world.SeedAsync(directory: false);
        var item = await AddItemAsync(world.WorkType, world.SiteA, world.Unit);
        using var admin = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.CatalogPurge);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var columnLock = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("LOCK TABLE plan.schedule_works IN ACCESS EXCLUSIVE MODE");

        var refusal = await ConflictAsync(PurgeAsync(admin, world.WorkType, 1));
        Assert.Equal(JsonValueKind.Null, refusal.GetProperty("planItemsPurge").ValueKind);
        Assert.Contains("Не удалось проверить", refusal.GetProperty("error").GetString());
        Assert.NotNull(await ItemAsync(item));
        Assert.Empty(await AuditAsync(world.WorkType));
    }

    private static Task<HttpResponseMessage> PurgeAsync(HttpClient client, Guid id, int count) =>
        client.PostAsJsonAsync($"/api/common-data/{id}/plan-items/purge", new { planItems = count });

    private static async Task<JsonElement> ConflictAsync(Task<HttpResponseMessage> action)
    {
        using var response = await action;
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        return await ReportWorld.JsonAsync(response);
    }

    private static void AssertCounts(JsonElement body, int planItems, int constructions, int references)
    {
        Assert.Equal(planItems, body.GetProperty("planItems").GetInt32());
        Assert.Equal(constructions, body.GetProperty("constructions").GetInt32());
        Assert.Equal(references, body.GetProperty("references").GetInt32());
    }

    private async Task<Guid> AddItemAsync(Guid work, Guid site, Guid unit, Guid? section = null)
    {
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var item = WorkPlanItem.Create(work, site, section, unit);
        db.WorkPlanItems.Add(item);
        await db.SaveChangesAsync();
        return item.Id;
    }

    private async Task<List<WorkPlanItem>> ItemsAsync(Guid work)
    {
        using var scope = host.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().WorkPlanItems
            .Where(item => item.WorkTypeId == work).ToListAsync();
    }

    private async Task<WorkPlanItem?> ItemAsync(Guid id)
    {
        using var scope = host.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().WorkPlanItems.FindAsync(id);
    }

    private async Task<ActivityRow[]> AuditAsync(Guid id)
    {
        using var scope = host.Services.CreateScope();
        var entries = await scope.ServiceProvider.GetRequiredService<IActivityLog>()
            .ReadAsync(0, 200, ActivityVisibility.Whole, ActivityActions.WorkPlanItemsPurged.Code);
        return [.. entries.Where(row => row.TargetId == id.ToString())];
    }
}

public sealed class WorkPlanItemPurgeHost : AssignmentHost
{
    protected override string ModuleCode => "plan,work";
    protected override string DatabaseSuffix => "plan30";

    internal Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> WithoutPlanAndWork() =>
        WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Modules:Enabled", "id");
            builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?> { ["Modules:Enabled"] = "id" }));
        });
}
