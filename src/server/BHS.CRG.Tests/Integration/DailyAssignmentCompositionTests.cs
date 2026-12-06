using BHS.CRG.Modules.Access;
using BHS.CRG.Modules.Exchange;
using BHS.CRG.Modules.Ports;
using BHS.CRG.Modules.Work.DailyAssignments;
using BHS.CRG.Modules.Work.Data;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

[Collection(AssignmentHost.Collection)]
public sealed class DailyAssignmentCompositionTests(AssignmentHost host)
{
    [Fact]
    public async Task Без_Plan_сохранённая_ручная_работа_видна_исполнителю()
    {
        var world = new AssignmentWorld(host);
        await world.ResetAsync();
        var type = await world.DirectoryAsync();
        var employee = await world.EmployeeAsync(type, "Монтажник дневного задания");
        var site = await world.SiteAsync("Стройка дневного задания");
        var date = new DateOnly(2026, 11, 1);
        await world.AssignedAsync(employee, site, AssignmentKind.Installer, "2026-11-01", "2026-11-30");

        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkDbContext>();
        var row = DailyAssignmentDecision.Manual(employee, site, date, Guid.NewGuid(), null, Guid.NewGuid(), "Маркировка");
        row.Update(80m, false);
        db.DailyAssignmentDecisions.Add(row);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var reader = scope.ServiceProvider.GetRequiredService<DailyAssignmentReader>();
        var constructions = scope.ServiceProvider.GetRequiredService<IModuleConstructions>();
        var construction = Assert.Single(await constructions.ListAsync(), c => c.Id == site);
        var loaded = await reader.ReadAsync(ModuleReader.Of(Guid.NewGuid(), "Монтажник", ["work.report.own"]),
            construction, date, employee, default);
        var item = Assert.Single(Assert.Single(loaded.Employees).Items);
        Assert.Equal(row.Id, item.Id);
        Assert.Equal("Маркировка", item.Name);
        Assert.Equal(80m, item.PlannedVolume);
        Assert.NotEqual("0", item.Version);
    }

    [Fact]
    public void График_учитывает_даты_и_исполнителя_сохранённая_строка_переживает_сдвиг()
    {
        var employee = Guid.NewGuid();
        var date = new DateOnly(2026, 12, 8);
        var work = new DailyAssignmentScheduleWork(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null,
            Guid.NewGuid(), "Кабель", date, date.AddDays(1), 500m, [employee]);
        var live = Assert.Single(DailyAssignmentComposition.Compose(employee, date, true, [work], []));
        Assert.Null(live.PlannedVolume);
        Assert.Empty(DailyAssignmentComposition.Compose(Guid.NewGuid(), date, true, [work], []));
        Assert.Empty(DailyAssignmentComposition.Compose(employee, date, false, [work], []));
        Assert.Empty(DailyAssignmentComposition.Compose(employee, date.AddDays(-1), true, [work], []));
        Assert.Empty(DailyAssignmentComposition.Compose(employee, date, true, [work with { Volume = 0m }], []));
        Assert.Single(DailyAssignmentComposition.Compose(employee, date, true, [work with { Volume = null }], []));

        var saved = live with { Id = Guid.NewGuid(), PlannedVolume = 80m };
        var moved = work with { Start = date.AddDays(1), End = date.AddDays(2) };
        Assert.Equal(saved, Assert.Single(DailyAssignmentComposition.Compose(employee, date, true, [moved], [saved])));
        var excluded = saved with { Excluded = true };
        Assert.Equal(excluded, Assert.Single(DailyAssignmentComposition.Compose(employee, date, true, [work], [excluded])));
    }
}
