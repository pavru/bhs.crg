using BHS.CRG.Api.Auth;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Net.Http.Json;
using BHS.CRG.Infrastructure.Persistence;
using System.Text.Json;
using System.Text.Json.Nodes;
using BHS.CRG.Application.Documents;
using BHS.CRG.Modules.Work;
using BHS.CRG.Modules.Work.Data;
using static BHS.CRG.Tests.Integration.ReportWorld;

namespace BHS.CRG.Tests.Integration;

[Collection(AssignmentHost.Collection)]
public sealed class ExtraDailyAssignmentTests(AssignmentHost host)
{
    private const string Root = "/api/work/daily-assignments";

    [Fact]
    public async Task Два_задания_дают_один_ограниченный_отчёт_и_обычный_адрес_проверяет_новые_строки()
    {
        var world = new ReportWorld(host);
        await world.SeedAsync();
        var (_, manager) = await world.ManagerAsync("Менеджер", world.SiteA, WorkModule.Assign);
        var (employee, installer) = await world.InstallerAsync("Монтажник");
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var replacement = Guid.NewGuid();
        var extra = $"{Root}/extra-sites/{world.SiteA}/employees/{employee}/dates/{Day16}/manual";
        foreach (var row in new[] { first, second, replacement })
        {
            using var made = await PutAsync(manager, $"{extra}/{row}", "0", new { workTypeId = world.WorkType });
            made.EnsureSuccessStatusCode();
        }

        var context = $"{Root}/mine/site-report-context?site={world.SiteA}&date={Day16}&shift=day";
        var firstLine = Guid.NewGuid();
        var secondLine = Guid.NewGuid();
        var unrelated = Guid.NewGuid();
        object Line(Guid id, Guid? assignment) => new
        {
            id, workTypeId = world.WorkType, unitId = world.Unit, volume = 10, dailyAssignmentId = assignment,
        };
        object Body(params object[] lines) => new
        {
            constructionId = world.SiteA, date = Day16, shift = "day", hours = 8, changeId = Guid.NewGuid(), lines,
        };
        using var arbitrary = await installer.PostAsJsonAsync("/api/work/reports",
            world.Draft(Guid.NewGuid(), world.SiteA, changeId: Guid.NewGuid()));
        Assert.Equal(HttpStatusCode.BadRequest, arbitrary.StatusCode);

        var firstPath = $"{Root}/mine/site-reports/{Guid.NewGuid()}";
        var secondPath = $"{Root}/mine/site-reports/{Guid.NewGuid()}";
        var create = Body(Line(firstLine, first));
        Assert.Equal(HttpStatusCode.BadRequest, (await PutAsync(installer, firstPath, null, create)).StatusCode);
        var attempted = await Task.WhenAll(PutAsync(installer, firstPath, "0", create), PutAsync(installer, secondPath, "0", create));
        using var created = Assert.Single(attempted, attempt => attempt.StatusCode == HttpStatusCode.Created);
        using var lost = Assert.Single(attempted, attempt => attempt.StatusCode == HttpStatusCode.Conflict);
        var saved = await JsonAsync(created);
        var id = saved.GetProperty("id").GetGuid();
        Assert.Equal(id, (await JsonAsync(lost)).GetProperty("existingId").GetGuid());
        var reportPath = $"{Root}/mine/site-reports/{id}";
        Assert.True(saved.GetProperty("hasExtraAssignmentScope").GetBoolean());
        var another = Body(Line(secondLine, second));
        using var duplicate = await PutAsync(installer, $"{Root}/mine/site-reports/{Guid.NewGuid()}", "0", another);
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.Equal(id, (await JsonAsync(duplicate)).GetProperty("existingId").GetGuid());

        var version = saved.GetProperty("version").GetString();
        using var updated = await PutAsync(installer, reportPath, version, Body(Line(firstLine, null), Line(secondLine, second)));
        updated.EnsureSuccessStatusCode();
        var two = await JsonAsync(updated);
        var noGrant = Body(Line(firstLine, null), Line(secondLine, null), Line(unrelated, null));
        Assert.Equal(HttpStatusCode.BadRequest, (await PutAsync(installer, $"/api/work/reports/{id}",
            two.GetProperty("version").GetString(), noGrant)).StatusCode);

        using var read = await installer.GetAsync(context);
        read.EnsureSuccessStatusCode();
        var result = await JsonAsync(read);
        Assert.True(result.GetProperty("restricted").GetBoolean());
        Assert.Equal(2, result.GetProperty("report").GetProperty("lines").GetArrayLength());
        Assert.Equal(1, await world.ReportCountAsync());

        using var replaced = await PutAsync(installer, $"/api/work/reports/{id}", two.GetProperty("version").GetString(),
            Body(Line(firstLine, replacement), Line(secondLine, null)));
        replaced.EnsureSuccessStatusCode();
        var changed = await JsonAsync(replaced);
        Assert.Equal(replacement, changed.GetProperty("lines")[0].GetProperty("dailyAssignmentId").GetGuid());

        await world.Assignments.AssignedAsync(employee, world.SiteA, AssignmentKind.Installer, Day16, Day16);
        using var unrestricted = await PutAsync(installer, $"/api/work/reports/{id}", changed.GetProperty("version").GetString(), noGrant);
        unrestricted.EnsureSuccessStatusCode();
        Assert.Equal(id, (await JsonAsync(unrestricted)).GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task Отменённое_задание_даёт_материалы_сохранённой_строки_для_подачи()
    {
        var world = new ReportWorld(host);
        await world.SeedAsync();
        var (_, manager) = await world.ManagerAsync("Менеджер", world.SiteA, WorkModule.Assign);
        var (employee, installer) = await world.InstallerAsync("Монтажник");
        var (_, other) = await world.InstallerAsync("Другой монтажник");

        var seed = new WorkTypeSeed(host);
        var work = (await seed.SendAsync(new GetCommonDataEntryQuery(world.WorkType)))!;
        var data = JsonNode.Parse(work.Data.RootElement.GetRawText())!.AsObject();
        data["Код"] = "01.07";
        data["Наименование"] = "Монтаж с материалом";
        data["ТребуетМатериалы"] = true;
        var kind = (await seed.RecordAsync(work.CompositeTypeId, "Монтаж с материалом", data.ToJsonString())).Id;
        var nomenclature = await seed.TypeAsync(TestDirectories.NomenclatureCode, "Номенклатура");
        using (var scope = host.Services.CreateScope())
            await TestDirectories.AssignRolesAsync(scope.ServiceProvider);
        var material = await seed.RecordAsync(nomenclature.Id, "Кабель ВВГ");

        var (assignment, reportId, lineId) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var site = $"{Root}/extra-sites/{world.SiteA}";
        using var issue = await PutAsync(manager, $"{site}/employees/{employee}/dates/{Day16}/manual/{assignment}",
            "0", new { workTypeId = kind });
        issue.EnsureSuccessStatusCode();

        var scoped = $"{Root}/mine/site-reports/{reportId}";
        var ordinary = $"/api/work/reports/{reportId}";
        var initial = new { id = lineId, dailyAssignmentId = assignment, workTypeId = kind, unitId = world.Unit, volume = 65m };
        object Body(object line) => new
        {
            constructionId = world.SiteA, date = Day16, shift = "day", hours = 8, changeId = Guid.NewGuid(),
            lines = new[] { line },
        };

        using var created = await PutAsync(installer, scoped, "0", Body(initial));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var saved = await JsonAsync(created);
        using var cancelled = await PutAsync(manager, $"{site}/manual/{assignment}",
            (await JsonAsync(issue)).GetProperty("version").GetString(), new { excluded = true });
        cancelled.EnsureSuccessStatusCode();

        var context = $"{Root}/mine/site-report-context?site={world.SiteA}&date={Day16}&shift=day";
        using var view = await installer.GetAsync(context);
        view.EnsureSuccessStatusCode();
        var result = await JsonAsync(view);
        Assert.Empty(result.GetProperty("items").EnumerateArray());
        var allowed = Assert.Single(result.GetProperty("savedMaterialLineIds").EnumerateArray());
        Assert.Equal(lineId, allowed.GetGuid());
        Assert.Equal(reportId, result.GetProperty("report").GetProperty("id").GetGuid());
        using var otherContext = await other.GetAsync(context);
        Assert.Equal(HttpStatusCode.NotFound, otherContext.StatusCode);
        using var oldPicker = await installer.GetAsync($"{Root}/mine/site-report-materials/{assignment}?site={world.SiteA}&date={Day16}");
        Assert.Equal(HttpStatusCode.NotFound, oldPicker.StatusCode);

        using var picker = await installer.GetAsync($"{scoped}/lines/{lineId}/materials?q=ВВГ");
        picker.EnsureSuccessStatusCode();
        var choice = Assert.Single((await JsonAsync(picker)).GetProperty("items").EnumerateArray());
        Assert.Equal(material.Id, choice.GetProperty("id").GetGuid());
        using var otherPicker = await other.GetAsync($"{scoped}/lines/{lineId}/materials");
        Assert.Equal(HttpStatusCode.NotFound, otherPicker.StatusCode);
        using var anotherLine = await installer.GetAsync($"{scoped}/lines/{Guid.NewGuid()}/materials");
        Assert.Equal(HttpStatusCode.NotFound, anotherLine.StatusCode);

        var submittedAt = new DateTimeOffset(2026, 11, 16, 18, 0, 0, TimeSpan.FromHours(3));
        var version = saved.GetProperty("version").GetString();
        using var refused = await SubmissionTests.SubmitAsync(installer, ordinary, version, submittedAt);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        var required = Assert.Single((await JsonAsync(refused)).GetProperty("requiredMissing").EnumerateArray());
        Assert.Equal("materials", required.GetProperty("field").GetString());

        using var edit = await PutAsync(installer, ordinary, version, Body(new
        {
            initial.id, initial.dailyAssignmentId, initial.workTypeId, initial.unitId, initial.volume,
            materials = new[] { new { nomenclatureId = material.Id } },
        }));
        edit.EnsureSuccessStatusCode();
        using var submitted = await SubmissionTests.SubmitAsync(installer, ordinary,
            (await JsonAsync(edit)).GetProperty("version").GetString(), submittedAt);
        submitted.EnsureSuccessStatusCode();
        Assert.Equal("submitted", (await JsonAsync(submitted)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task Executive_has_extra_daily_assignment_permission_with_read_permissions()
    {
        _ = host.CreateClient();
        using var scope = host.Services.CreateScope();
        var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
        var executive = (await roles.FindByNameAsync("Executive"))!;
        var granted = (await roles.GetClaimsAsync(executive)).Where(c => c.Type == RoleSynchronizer.PermissionClaim)
            .Select(c => c.Value).ToArray();

        Assert.Contains("work.dailyassignment.all", granted);
        Assert.Contains("*.read.all", granted);
        Assert.DoesNotContain("work.assignment.edit", granted);
        Assert.DoesNotContain("work.sites.all", granted);
        Assert.DoesNotContain("work.report.review", granted);
    }

    [Fact]
    public async Task Право_выдачи_допускает_стройки_по_трём_основаниям()
    {
        var world = new ReportWorld(host);
        await world.SeedAsync();
        var (managerEmployee, manager) = await world.ManagerAsync("Менеджер", world.SiteA, WorkModule.Assign);
        var eastern = await world.Assignments.SiteAsync("Восточная стройка", "Asia/Vladivostok");
        await world.Assignments.AssignedAsync(managerEmployee, eastern, AssignmentKind.Manager, "2026-10-01", "2026-10-31");
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.GetAsync($"{Root}/extra-sites/{eastern}?date=2026-10-31")).StatusCode);
        var (_, second) = await world.ManagerAsync("Другой менеджер", world.SiteA, WorkModule.Assign);
        var (directorId, director) = await world.Assignments.UserAsync("Руководитель", WorkModule.DailyAssignmentAll);
        var (_, all) = await world.Assignments.UserAsync("Действующая пара", WorkModule.Assign, WorkModule.SitesAll);
        var (_, scopeOnly) = await world.Assignments.UserAsync("Только охват", WorkModule.SitesAll);
        var employee = await world.EmployeeAsync("Монтажник");

        var path = $"{Root}/extra-sites/{world.SiteA}";
        var foreign = $"{Root}/extra-sites/{world.SiteB}";
        var body = new { workTypeId = world.WorkType, plannedVolume = 80m };
        var row = Guid.NewGuid();
        var create = $"{path}/employees/{employee}/dates/{Day16}/manual/{row}";
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.GetAsync($"{foreign}/candidates?date={Day16}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await scopeOnly.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await director.GetAsync($"{Root}/sites/{world.SiteA}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await PutAsync(director, $"{Root}/sites/{world.SiteA}/source/{Guid.NewGuid()}", "0", new { })).StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest, (await PutAsync(manager, create, null, body)).StatusCode);
        using var created = await PutAsync(manager, create, "0", body);
        created.EnsureSuccessStatusCode();
        var saved = await JsonAsync(created);
        Assert.True(saved.GetProperty("isExtra").GetBoolean());
        var version = saved.GetProperty("version").GetString();
        Assert.Equal(HttpStatusCode.Conflict, (await PutAsync(manager, create, "0", body)).StatusCode);
        var change = new { plannedVolume = 85m, excluded = false };
        Assert.Equal(HttpStatusCode.OK, (await PutAsync(second, $"{path}/manual/{row}", version, change)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await PutAsync(manager, $"{path}/manual/{row}", version, change)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await PutAsync(manager, $"{Root}/sites/{world.SiteA}/manual/{row}", version, change)).StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden,
            (await PutAsync(manager, $"{foreign}/employees/{employee}/dates/{Day16}/manual/{Guid.NewGuid()}", "0", body)).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await PutAsync(director, $"{foreign}/employees/{employee}/dates/{Day16}/manual/{Guid.NewGuid()}", "0", body)).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await PutAsync(all, $"{foreign}/employees/{employee}/dates/{Day16}/manual/{Guid.NewGuid()}", "0", body)).StatusCode);
        using var scope = host.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = (await users.FindByIdAsync(directorId.ToString()))!;
        var role = Assert.Single(await users.GetRolesAsync(user));
        var editor = scope.ServiceProvider.GetRequiredService<RoleEditor>();
        var revoked = await editor.SetPermissionsAsync(role, [], CancellationToken.None);
        Assert.Null(revoked.Error);
        Assert.Equal(HttpStatusCode.Unauthorized, (await director.GetAsync(foreign)).StatusCode);
    }

    [Fact]
    public async Task Разовая_выдача_видна_исполнителю_без_назначения_до_отмены()
    {
        var world = new ReportWorld(host);
        await world.SeedAsync();
        var (_, manager) = await world.ManagerAsync("Менеджер", world.SiteA, WorkModule.Assign);
        var (employee, installer) = await world.InstallerAsync("Иван Соколов");
        var (_, other) = await world.InstallerAsync("Другой монтажник");
        var otherSection = await new WorkTypeSeed(host).SendAsync(new CreateSectionCommand(world.SiteB, "Чужой раздел"));
        var dismissed = await world.Assignments.EmployeeAsync(world.EmployeeType, "Уволенный", dismissed: Day16);
        var path = $"{Root}/extra-sites/{world.SiteA}";
        using var candidates = await manager.GetAsync($"{path}/candidates?date={Day16}&q=Соколов");
        candidates.EnsureSuccessStatusCode();
        var who = Assert.Single((await JsonAsync(candidates)).GetProperty("items").EnumerateArray());
        Assert.Equal(employee, who.GetProperty("employeeId").GetGuid());
        Assert.False(who.GetProperty("assigned").GetBoolean());

        var row = Guid.NewGuid();
        var create = $"{path}/employees/{employee}/dates/{Day16}/manual/{row}";
        Assert.Equal(HttpStatusCode.BadRequest, (await PutAsync(manager,
            $"{path}/employees/{dismissed}/dates/{Day16}/manual/{Guid.NewGuid()}", "0",
            new { workTypeId = world.WorkType })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PutAsync(manager, create, "0",
            new { workTypeId = world.WorkType, sectionId = otherSection.Id })).StatusCode);
        using var created = await PutAsync(manager, create, "0", new { workTypeId = world.WorkType, plannedVolume = 8m });
        created.EnsureSuccessStatusCode();

        var mine = $"{Root}/mine?date={Day16}";
        var ownSite = Assert.Single((await JsonAsync(await installer.GetAsync(mine))).GetProperty("items").EnumerateArray());
        var person = Assert.Single(ownSite.GetProperty("employees").EnumerateArray());
        Assert.False(person.GetProperty("assigned").GetBoolean());
        var own = Assert.Single(person.GetProperty("items").EnumerateArray());
        Assert.Equal(row, own.GetProperty("id").GetGuid());
        Assert.True(!own.TryGetProperty("sectionId", out var section) || section.ValueKind == JsonValueKind.Null);
        Assert.Empty((await JsonAsync(await other.GetAsync(mine))).GetProperty("items").EnumerateArray());

        var version = (await JsonAsync(created)).GetProperty("version").GetString();
        using var cancelled = await PutAsync(manager, $"{path}/manual/{row}", version, new { plannedVolume = 8m, excluded = true });
        cancelled.EnsureSuccessStatusCode();
        Assert.Empty((await JsonAsync(await installer.GetAsync(mine))).GetProperty("items").EnumerateArray());
    }
}
