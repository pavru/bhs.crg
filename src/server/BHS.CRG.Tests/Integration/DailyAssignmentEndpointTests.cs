using System.Net;
using System.Text.Json;
using BHS.CRG.Application.Documents;
using BHS.CRG.Modules.Work;
using BHS.CRG.Modules.Work.Data;
using static BHS.CRG.Tests.Integration.ReportWorld;

namespace BHS.CRG.Tests.Integration;

[Collection(AssignmentHost.Collection)]
public sealed class DailyAssignmentEndpointTests(AssignmentHost host)
{
    private const string Root = "/api/work/daily-assignments";

    [Fact]
    public async Task Менеджер_без_прав_на_отчёты_выбирает_стройку_и_работу_без_Plan()
    {
        var world = new ReportWorld(host);
        await world.SeedAsync();
        var manager = await world.EmployeeAsync("Менеджер");
        var (user, office) = await world.Assignments.UserAsync("Менеджер", WorkModule.Assign);
        await world.Assignments.LinkAsync(manager, user);
        await world.Assignments.AssignedAsync(manager, world.SiteA, AssignmentKind.Manager, "2026-10-01", null);

        var sites = await ReadAsync(office, $"{Root}/sites");
        var site = Assert.Single(sites.GetProperty("items").EnumerateArray());
        Assert.Equal(world.SiteA, site.GetProperty("id").GetGuid());
        Assert.Equal("2026-10-31", site.GetProperty("today").GetString());
        var catalog = await ReadAsync(office, $"{Root}/sites/{world.SiteA}/catalog/work-types?q=01.02");
        var item = Assert.Single(catalog.GetProperty("items").EnumerateArray());
        Assert.Equal(world.WorkType, item.GetProperty("id").GetGuid());
        Assert.Equal(world.Unit, item.GetProperty("unitId").GetGuid());
        Assert.Equal("м", item.GetProperty("unitName").GetString());
        Assert.Equal(HttpStatusCode.Forbidden,
            (await office.GetAsync($"{Root}/sites/{world.SiteB}/catalog/work-types")).StatusCode);

        var (_, all) = await world.Assignments.UserAsync("Работает на всех стройках", WorkModule.Assign, WorkModule.SitesAll);
        Assert.Equal(2, (await ReadAsync(all, $"{Root}/sites")).GetProperty("items").GetArrayLength());
        var (_, scopeOnly) = await world.Assignments.UserAsync("Только охват", WorkModule.SitesAll);
        Assert.Equal(HttpStatusCode.Forbidden, (await scopeOnly.GetAsync($"{Root}/sites")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await scopeOnly.GetAsync($"{Root}/sites/{world.SiteA}/catalog/work-types")).StatusCode);
    }

    [Fact]
    public async Task Подписи_сохранённых_строк_видны_в_задании_а_полный_список_разделов_только_менеджеру()
    {
        var world = new ReportWorld(host);
        await world.SeedAsync();
        var section = await new WorkTypeSeed(host).SendAsync(new CreateSectionCommand(world.SiteA, "Этаж 2"));
        var (_, office) = await world.ManagerAsync("Менеджер", world.SiteA, WorkModule.Assign);
        var (employee, installer) = await world.InstallerAsync("Монтажник");
        await world.Assignments.AssignedAsync(employee, world.SiteA, AssignmentKind.Installer, "2026-11-16", "2026-11-16");
        var site = $"{Root}/sites/{world.SiteA}";
        var manual = $"{site}/employees/{employee}/dates/{Day16}/manual";
        using var sectionWrite = await PutAsync(office, $"{manual}/{Guid.NewGuid()}", "0",
            new { workTypeId = world.WorkType, sectionId = section.Id });
        sectionWrite.EnsureSuccessStatusCode();
        using var siteWrite = await PutAsync(office, $"{manual}/{Guid.NewGuid()}", "0", new { workTypeId = world.WorkType });
        siteWrite.EnsureSuccessStatusCode();

        var managerSite = await ReadAsync(office, $"{site}?date={Day16}");
        Assert.Equal(section.Id, Assert.Single(managerSite.GetProperty("sections").EnumerateArray()).GetProperty("id").GetGuid());
        var mine = await ReadAsync(installer, $"{Root}/mine?date={Day16}");
        var ownSite = Assert.Single(mine.GetProperty("items").EnumerateArray());
        Assert.True(!ownSite.TryGetProperty("sections", out var sections) || sections.ValueKind == JsonValueKind.Null);
        var rows = Assert.Single(ownSite.GetProperty("employees").EnumerateArray()).GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(2, rows.Length);
        Assert.All(rows, row => Assert.Equal("м", row.GetProperty("unitName").GetString()));
        var inSection = Assert.Single(rows, row => row.TryGetProperty("sectionId", out var id) && id.ValueKind == JsonValueKind.String);
        Assert.Equal("Этаж 2", inSection.GetProperty("sectionName").GetString());
        var wholeSite = Assert.Single(rows, row => !row.TryGetProperty("sectionId", out var id) || id.ValueKind == JsonValueKind.Null);
        Assert.True(!wholeSite.TryGetProperty("sectionName", out var name) || name.ValueKind == JsonValueKind.Null);
        Assert.Empty((await ReadAsync(installer, $"{Root}/mine?date=2026-11-17")).GetProperty("items").EnumerateArray());
    }

    private static async Task<JsonElement> ReadAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        response.EnsureSuccessStatusCode();
        return await JsonAsync(response);
    }

    [Fact]
    public async Task Менеджер_редактирует_свою_стройку_а_монтажник_читает_только_себя()
    {
        var world = new ReportWorld(host);
        await world.SeedAsync();
        var (manager, office) = await world.ManagerAsync("Менеджер", world.SiteA, WorkModule.Assign);
        Assert.NotEqual(Guid.Empty, manager);
        var (employee, phone) = await world.InstallerAsync("Монтажник");
        var (other, otherPhone) = await world.InstallerAsync("Другой монтажник");
        foreach (var id in new[] { employee, other })
            await world.Assignments.AssignedAsync(id, world.SiteA, AssignmentKind.Installer, "2026-10-01", "2026-11-30");

        var site = $"{Root}/sites/{world.SiteA}";
        var row = Guid.NewGuid();
        var path = $"{site}/employees/{employee}/dates/{Day16}/manual/{row}";
        var body = new { workTypeId = world.WorkType, plannedVolume = 80m };
        Assert.Equal(HttpStatusCode.Forbidden, (await phone.GetAsync($"{site}?date={Day16}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await office.GetAsync($"{Root}/sites/{world.SiteB}?date={Day16}")).StatusCode);
        var (_, scopeOnlyClient) = await world.Assignments.UserAsync("Охват без права назначать", WorkModule.SitesAll);
        using var scopeOnly = scopeOnlyClient;
        Assert.Equal(HttpStatusCode.Forbidden, (await scopeOnly.GetAsync($"{site}?date={Day16}")).StatusCode);
        var (_, allSitesClient) = await world.Assignments.UserAsync("Менеджер всех строек", WorkModule.Assign, WorkModule.SitesAll);
        using var allSites = allSitesClient;
        Assert.Equal(HttpStatusCode.OK, (await allSites.GetAsync($"{Root}/sites/{world.SiteB}?date={Day16}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PutAsync(office, path, null, body)).StatusCode);

        var responses = await Task.WhenAll(PutAsync(office, path, "0", body), PutAsync(office, path, "0", body));
        var saved = await JsonAsync(Assert.Single(responses, response => response.StatusCode == HttpStatusCode.OK));
        Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Conflict);
        var version = saved.GetProperty("version").GetString();
        Assert.Equal(row, saved.GetProperty("id").GetGuid());
        Assert.Equal(HttpStatusCode.Conflict, (await PutAsync(office, path, "0", body with { plannedVolume = 90m })).StatusCode);

        var own = await JsonAsync(await phone.GetAsync($"{Root}/mine?date={Day16}"));
        var ownSite = Assert.Single(own.GetProperty("items").EnumerateArray());
        var ownEmployee = Assert.Single(ownSite.GetProperty("employees").EnumerateArray());
        Assert.Equal(employee, ownEmployee.GetProperty("employeeId").GetGuid());
        Assert.Equal(80m, Assert.Single(ownEmployee.GetProperty("items").EnumerateArray()).GetProperty("plannedVolume").GetDecimal());
        var otherOwn = await JsonAsync(await otherPhone.GetAsync($"{Root}/mine?date={Day16}"));
        var otherSite = Assert.Single(otherOwn.GetProperty("items").EnumerateArray());
        Assert.Empty(Assert.Single(otherSite.GetProperty("employees").EnumerateArray()).GetProperty("items").EnumerateArray());

        var change = $"{site}/manual/{row}";
        var excluded = new { excluded = true, plannedVolume = 80m };
        Assert.Equal(HttpStatusCode.OK, (await PutAsync(office, change, version, excluded)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await PutAsync(office, change, version, excluded)).StatusCode);
        var updated = await JsonAsync(await phone.GetAsync($"{Root}/mine?date={Day16}"));
        var updatedSite = Assert.Single(updated.GetProperty("items").EnumerateArray());
        Assert.Empty(Assert.Single(updatedSite.GetProperty("employees").EnumerateArray()).GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task Сегодня_считается_в_поясе_каждой_стройки()
    {
        var world = new ReportWorld(host);
        await world.SeedAsync();
        var (employee, phone) = await world.InstallerAsync("Монтажник");
        var farEast = await world.Assignments.SiteAsync("Стройка на востоке", "Asia/Vladivostok");
        foreach (var site in new[] { world.SiteA, farEast })
            await world.Assignments.AssignedAsync(employee, site, AssignmentKind.Installer, "2026-10-01", "2026-11-30");

        var own = await JsonAsync(await phone.GetAsync($"{Root}/mine"));
        var dates = own.GetProperty("items").EnumerateArray()
            .ToDictionary(item => item.GetProperty("constructionId").GetGuid(), item => item.GetProperty("date").GetString());
        Assert.Equal("2026-10-31", dates[world.SiteA]);
        Assert.Equal("2026-11-01", dates[farEast]);
    }
}
