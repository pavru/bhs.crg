using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Modules.Access;
using BHS.CRG.Modules.Exchange;
using BHS.CRG.Modules.Plan;
using BHS.CRG.Tests.Integration;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using static BHS.CRG.Tests.Plan.OfferDerivativeScenario;
using static BHS.CRG.Tests.Plan.ScheduleScenario;

namespace BHS.CRG.Tests.Plan;

[Collection(PlanOnlyCollection.Name)]
public sealed class DailyAssignmentSchedulesTests(PlanOnlyHost host)
{
    [Fact]
    public async Task Свои_работы_ограничены_стройкой_и_исполнителем()
    {
        var scenario = await CreateAsync(host);
        var schedule = await scenario.BuildAsync();
        var employee = await ScheduleWorkTests.EmployeeAsync(host);
        var other = await ScheduleWorkTests.EmployeeAsync(host);
        var ownWork = await AddWorkAsync(scenario, schedule, employee, other);
        var otherWork = await AddWorkAsync(scenario, schedule, other);

        using var scope = host.Services.CreateScope();
        var services = scope.ServiceProvider;
        var users = services.GetRequiredService<UserManager<ApplicationUser>>();
        var account = new ApplicationUser { UserName = $"assignments-{Guid.NewGuid():N}" };
        Assert.True((await users.CreateAsync(account)).Succeeded);
        var db = services.GetRequiredService<AppDbContext>();
        db.EmployeeAccounts.Add(EmployeeAccount.Link(employee, account.Id, account.UserName));
        await db.SaveChangesAsync();

        var contract = Contract(services);
        var installer = ModuleReader.Of(account.Id, "Монтажник", [IDailyAssignmentSchedules.OwnPermission]);
        var construction = scenario.Site.Construction;
        var work = Assert.Single(Shown(await contract.ReadAsync(installer, construction, Id(schedule), own: true)));
        Assert.Equal(Id(ownWork), work.Id);
        Assert.Equal([employee], work.EmployeeIds);
        Assert.Equal(80m, work.Volume);
        Assert.Equal(new DateOnly(2026, 12, 8), work.Start);
        Assert.Empty(Shown(await contract.ReadAsync(installer, Guid.NewGuid(), Id(schedule), own: true)));
        Assert.IsType<ContractAnswer<IReadOnlyList<DailyAssignmentScheduleWork>>.Hidden>(
            await contract.ReadAsync(installer, construction, Id(schedule), own: false));

        var manager = ModuleReader.Of(Guid.NewGuid(), "Менеджер", [PlanModule.ScheduleRead]);
        var listed = Assert.Single(Shown(await contract.ListAsync(manager, construction, own: false)));
        Assert.Equal(Id(schedule), listed.Id);
        Assert.Empty(Shown(await contract.ListAsync(manager, Guid.NewGuid(), own: false)));
        var all = Shown(await contract.ReadAsync(manager, construction, Id(schedule), own: false));
        Assert.Equal(2, all.Count);
        Assert.Contains(all, w => w.Id == Id(otherWork));
        Assert.IsType<ContractAnswer<IReadOnlyList<DailyAssignmentSchedule>>.SystemRefused>(
            await contract.ListAsync(ModuleReader.OfSystem("Проверка"), construction, own: false));
    }

    private static async Task<JsonElement> AddWorkAsync(
        ScheduleScenario scenario, JsonElement schedule, params Guid[] employees)
    {
        var classifier = await EstimateSeed.ClassifierAsync(scenario.Host);
        return await ReadAsync(scenario.Editor.PostAsJsonAsync($"{ScheduleUrl(schedule)}/works",
            new
            {
                workTypeId = classifier.WorkType,
                sectionId = scenario.Site.Section,
                work = new { volume = 80m, start = "2026-12-08", end = "2026-12-10", employeeIds = employees },
            }));
    }

    private static IDailyAssignmentSchedules Contract(IServiceProvider services) =>
        Assert.IsType<ModuleContractAnswer<IDailyAssignmentSchedules>.Connected>(
            services.GetRequiredService<IModuleContracts>().Get<IDailyAssignmentSchedules>()).Contract;

    private static T Shown<T>(ContractAnswer<T> answer) => Assert.IsType<ContractAnswer<T>.Shown>(answer).Value;
}
