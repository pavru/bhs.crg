using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Modules.Ports;
using BHS.CRG.Modules.Work;
using BHS.CRG.Modules.Work.Data;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public sealed class Work65StandFactAttribute : FactAttribute
{
    public Work65StandFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("BHS_WORK65_STAND")))
            Skip = "Изолированный стенд сквозной приёмки WORK-65 запускается вручную.";
    }
}

public sealed class Work65LocalStandTests
{
    [Work65StandFact]
    public async Task HostsOnlyWorkForBrowserAndField()
    {
        var folder = Environment.GetEnvironmentVariable("BHS_WORK65_STAND")!;
        await using var host = new Work65StandHost();
        await host.InitializeAsync();
        var world = new ReportWorld(host);
        await world.SeedAsync();
        var (employee, installer) = await world.InstallerAsync("Иван Соколов");
        var (managerId, manager) = await world.Assignments.UserAsync("Мария Власова", WorkModule.NonProjectAssign);
        var (otherId, other) = await world.Assignments.UserAsync("Олег Лебедев", WorkModule.NonProjectAssign);
        var (reviewId, reviewer) = await world.Assignments.UserAsync("Руководитель",
            WorkModule.NonProjectReview, WorkModule.ReportRead, WorkModule.ReportReview, WorkModule.SitesAll, WorkModule.DevicesManage);
        using var scope = host.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var day = await scope.ServiceProvider.GetRequiredService<IModuleClock>().TodayAsync();
        var date = day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        await world.Assignments.AssignedAsync(employee, world.SiteA, AssignmentKind.Installer, date, date);
        var siteReport = Guid.NewGuid();
        using var saved = await installer.PostAsJsonAsync("/api/work/reports", world.Draft(siteReport, world.SiteA, 6, date: date));
        var siteVersion = ReviewWorld.Version(await FieldReportClient.ReadAsync(saved, HttpStatusCode.Created));
        using var submitted = await installer.SendAsync(AssignmentWorld.Versioned(HttpMethod.Post,
            $"/api/work/reports/{siteReport}/submit", siteVersion));
        using var accepted = await reviewer.SendAsync(AssignmentWorld.Versioned(HttpMethod.Post,
            $"/api/work/reports/{siteReport}/accept", ReviewWorld.Version(await FieldReportClient.ReadAsync(submitted, HttpStatusCode.OK))));
        accepted.EnsureSuccessStatusCode();

        using var invite = await reviewer.PostAsJsonAsync($"/api/work/devices/employees/{employee}/invitations",
            new { serverUrl = host.Address, transport = "http" });
        invite.EnsureSuccessStatusCode();
        var invitation = await ReportWorld.JsonAsync(invite);
        var fixture = new
        {
            address = host.Address, invitation, date,
            employee, report = Guid.NewGuid(),
            manager = (await users.FindByIdAsync(managerId.ToString()))!.Email,
            other = (await users.FindByIdAsync(otherId.ToString()))!.Email,
            reviewer = (await users.FindByIdAsync(reviewId.ToString()))!.Email,
        };
        var staged = Path.Combine(folder, "fixtures.tmp");
        await File.WriteAllTextAsync(staged, JsonSerializer.Serialize(fixture));
        File.Move(staged, Path.Combine(folder, "fixtures.json"), overwrite: true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(25));
        while (!File.Exists(Path.Combine(folder, "stop"))) await Task.Delay(500, timeout.Token);
    }

    private sealed class Work65StandHost : AssignmentHost
    {
        protected override string DatabaseSuffix => "work65_live";

        internal Work65StandHost()
        {
            ModuleTime = DateTimeOffset.UtcNow;
            UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        }

        internal string Address => Services.GetRequiredService<IServer>().Features
            .Get<IServerAddressesFeature>()!.Addresses.Single();
    }
}
