using System.Text.Json;
using BHS.CRG.Application.Documents;
using BHS.CRG.Modules.Access;
using BHS.CRG.Modules.Exchange;
using BHS.CRG.Modules.Work;
using BHS.CRG.Modules.Work.DailyAssignments;
using BHS.CRG.Modules.Work.Data;
using BHS.CRG.Tests.Integration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Work;

[Collection(AssignmentHost.Collection)]
public sealed class EstimateActualWorksTests(AssignmentHost host) : IAsyncLifetime
{
    private readonly CrewWorld crew = new(host);
    private readonly ModuleReader reader = ModuleReader.Of(Guid.NewGuid(), "Сметчик", [WorkModule.FactsRead]);

    public Task InitializeAsync() => crew.SeedAsync();

    public Task DisposeAsync()
    {
        host.ClosureTime = null;
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Split_contains_only_accepted_fact_and_keeps_a_link_when_the_schedule_work_is_absent()
    {
        var (_, manager) = await crew.Reports.ManagerAsync("Менеджер", crew.Site);
        var addressed = await SubmitAsync(10);
        var residual = await SubmitAsync(21);
        var scheduleWorkId = Guid.NewGuid();
        await CreditAsync(addressed.Line, scheduleWorkId);
        await AcceptAsync(manager, addressed.Report, addressed.Submitted);

        var waiting = await ReadAsync();
        Assert.Equal((scheduleWorkId, 10m), (Assert.Single(waiting.Items).ScheduleWorkId!.Value, waiting.Items[0].Work.Volume));
        Assert.Equal(1, waiting.Diagnostics.AwaitingAcceptance);

        await AcceptAsync(manager, residual.Report, residual.Submitted);
        var published = await ReadAsync();
        Assert.Equal(21m, Assert.Single(published.Items, item => item.ScheduleWorkId is null).Work.Volume);
        Assert.Equal(10m, Assert.Single(published.Items, item => item.ScheduleWorkId == scheduleWorkId).Work.Volume);
        Assert.All(published.Items, item => Assert.False(item.NeedsReview));

        using var scope = host.Services.CreateScope();
        var contracts = scope.ServiceProvider.GetRequiredService<IModuleContracts>();
        var original = Assert.IsType<ModuleContractAnswer<IActualWorks>.Connected>(contracts.Get<IActualWorks>()).Contract;
        var aggregate = Assert.IsType<ContractAnswer<ActualWorksAnswer>.Shown>(await original.ReadAsync(reader, new(crew.Site))).Value;
        Assert.Equal(Assert.Single(aggregate.Items).Volume, published.Items.Sum(item => item.Work.Volume));
        Assert.False(published.Diagnostics.IsPartial());

        var denied = await Connected(contracts).ReadForEstimateAsync(ModuleReader.Of(Guid.NewGuid(), "Читатель", []), new(crew.Site));
        Assert.Equal(WorkModule.FactsRead, Assert.IsType<ContractAnswer<EstimateActualWorksAnswer>.Hidden>(denied).Permission);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Crew_is_published_once_even_when_member_targets_disagree(bool sameTarget)
    {
        var (_, manager) = await crew.Reports.ManagerAsync("Менеджер", crew.Site, WorkModule.CrewApprove);
        var first = await SubmitAsync(15, isCrew: true);
        var second = await SubmitAsync(18, isCrew: true);
        var workId = Guid.NewGuid();
        await CreditAsync(first.Line, workId);
        await CreditAsync(second.Line, sameTarget ? workId : Guid.NewGuid());
        var group = Assert.Single(await crew.GroupsAsync(manager));
        await CrewWorld.JsonAsync(await CrewWorld.ApproveAsync(manager, group.GetProperty("id").GetGuid(),
            ReviewWorld.Version(group), 21));
        await AcceptAsync(manager, first.Report, first.Submitted);
        await AcceptAsync(manager, second.Report, second.Submitted);

        var fact = Assert.Single((await ReadAsync()).Items);
        Assert.Equal(21m, fact.Work.Volume);
        Assert.Equal(sameTarget ? workId : (Guid?)null, fact.ScheduleWorkId);
        Assert.Equal(!sameTarget, fact.NeedsReview);
    }

    [Theory]
    [InlineData(21)]
    [InlineData(15)]
    public async Task A_replaced_accepted_line_changes_the_fingerprint_even_when_the_total_stays_equal(int correctedVolume)
    {
        var (_, manager) = await crew.Reports.ManagerAsync("Менеджер", crew.Site);
        var input = await SubmitAsync(21, date: WorkPeriodWorld.OctoberEnd);
        var accepted = await AcceptAsync(manager, input.Report, input.Submitted);
        var before = Assert.Single((await ReadAsync()).Items);
        host.ClosureTime = AssignmentHost.Now.AddDays(5);
        var period = new WorkPeriodWorld(host);
        await WorkPeriodWorld.CloseAsync(await period.CloserAsync());
        await CrewWorld.JsonAsync(await ReportCorrectionTests.PostAsync(manager, input.Report, ReviewWorld.Version(accepted), new
        {
            reason = "Замена строки по акту", constructionId = crew.Site, date = WorkPeriodWorld.OctoberEnd, shift = "day", hours = 8,
            lines = new[] { new { id = Guid.NewGuid(), workTypeId = crew.Reports.WorkType, unitId = crew.Reports.Unit, volume = correctedVolume } },
        }));

        var corrected = Assert.Single((await ReadAsync()).Items);
        Assert.Equal((decimal)correctedVolume, corrected.Work.Volume);
        Assert.NotEqual(before.Fingerprint, corrected.Fingerprint);
    }

    [Fact]
    public async Task Correcting_one_line_preserves_the_fingerprint_of_another_fact_in_the_same_report()
    {
        var section = (await new WorkTypeSeed(host).SendAsync(new CreateSectionCommand(crew.Site, "Корпус"))).Id;
        var (_, installer) = await crew.Reports.InstallerAsync("Монтажник");
        var (_, manager) = await crew.Reports.ManagerAsync("Менеджер", crew.Site);
        var report = Guid.NewGuid();
        var changed = Guid.NewGuid();
        var unchanged = Guid.NewGuid();
        object Body(decimal volume) => new
        {
            id = report, reason = "Исправление по акту", constructionId = crew.Site,
            date = WorkPeriodWorld.OctoberEnd, shift = "day", hours = 8,
            lines = new[]
            {
                new { id = changed, workTypeId = crew.Reports.WorkType, unitId = crew.Reports.Unit, sectionId = (Guid?)null, volume },
                new { id = unchanged, workTypeId = crew.Reports.WorkType, unitId = crew.Reports.Unit, sectionId = (Guid?)section, volume = 12m },
            },
        };
        var draft = await CrewWorld.CreateAsync(installer, Body(21m));
        var submitted = await CrewWorld.JsonAsync(await SubmissionTests.SubmitAsync(installer, $"/api/work/reports/{report}",
            ReviewWorld.Version(draft), new DateTimeOffset(2026, 11, 1, 7, 0, 0, TimeSpan.FromHours(3))));
        var accepted = await AcceptAsync(manager, report, submitted);
        var before = (await ReadAsync()).Items.ToDictionary(fact => fact.Work.PlanItemId);
        Assert.Equal(2, before.Count);

        host.ClosureTime = AssignmentHost.Now.AddDays(5);
        await WorkPeriodWorld.CloseAsync(await new WorkPeriodWorld(host).CloserAsync());
        await CrewWorld.JsonAsync(await ReportCorrectionTests.PostAsync(manager, report, ReviewWorld.Version(accepted), Body(15m)));

        var after = (await ReadAsync()).Items;
        Assert.Equal(2, after.Count);
        var changedFact = Assert.Single(after, fact => fact.Work.SectionId is null);
        Assert.Equal(15m, changedFact.Work.Volume);
        Assert.NotEqual(before[changedFact.Work.PlanItemId].Fingerprint, changedFact.Fingerprint);
        var unchangedFact = Assert.Single(after, fact => fact.Work.SectionId == section);
        Assert.Equal(before[unchangedFact.Work.PlanItemId], unchangedFact);
    }

    private async Task<(Guid Report, Guid Line, JsonElement Submitted)> SubmitAsync(
        decimal volume, bool isCrew = false, string date = ReportWorld.Day16)
    {
        var (_, installer) = await crew.Reports.InstallerAsync("Монтажник");
        var report = Guid.NewGuid();
        var line = Guid.NewGuid();
        var body = isCrew ? crew.Body(report, line, volume, date: date)
            : crew.Reports.Draft(report, crew.Site, date: date, lineId: line, volume: volume);
        var draft = await CrewWorld.CreateAsync(installer, body);
        var submitted = date == ReportWorld.Day16 ? await CrewWorld.SubmitAsync(installer, report, draft)
            : await CrewWorld.JsonAsync(await SubmissionTests.SubmitAsync(installer, $"/api/work/reports/{report}",
                ReviewWorld.Version(draft), new DateTimeOffset(2026, 11, 1, 7, 0, 0, TimeSpan.FromHours(3))));
        return (report, line, submitted);
    }

    private async Task CreditAsync(Guid lineId, Guid scheduleWorkId)
    {
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkDbContext>();
        var line = await db.Set<ReportLine>().SingleAsync(l => l.Id == lineId);
        db.DailyAssignmentCredits.Add(DailyAssignmentCredit.Create(line, scheduleWorkId, Guid.NewGuid(), AssignmentHost.Now));
        await db.SaveChangesAsync();
    }

    private static Task<JsonElement> AcceptAsync(HttpClient manager, Guid report, JsonElement submitted) =>
        AcceptReportAsync(manager, report, ReviewWorld.Version(submitted));

    private static async Task<JsonElement> AcceptReportAsync(HttpClient manager, Guid report, string? version) =>
        await CrewWorld.JsonAsync(await ReviewWorld.AcceptAsync(manager, report, version));

    private async Task<EstimateActualWorksAnswer> ReadAsync()
    {
        using var scope = host.Services.CreateScope();
        var provider = Connected(scope.ServiceProvider.GetRequiredService<IModuleContracts>());
        return Assert.IsType<ContractAnswer<EstimateActualWorksAnswer>.Shown>(
            await provider.ReadForEstimateAsync(reader, new(crew.Site))).Value;
    }

    private static IEstimateActualWorks Connected(IModuleContracts contracts) =>
        Assert.IsType<ModuleContractAnswer<IEstimateActualWorks>.Connected>(contracts.Get<IEstimateActualWorks>()).Contract;
}
