using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Application.Backup;
using BHS.CRG.Application.Common;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Modules.Exchange;
using BHS.CRG.Modules.Plan;
using BHS.CRG.Modules.Plan.Data;
using BHS.CRG.Modules.Ports;
using BHS.CRG.Tests.Common;
using BHS.CRG.Tests.Integration;
using BHS.CRG.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using static BHS.CRG.Tests.Plan.OfferDerivativeScenario;
using static BHS.CRG.Tests.Plan.ScheduleScenario;

namespace BHS.CRG.Tests.Plan;

public sealed class PositionProgressTests(PositionProgressProbeHost host) : IClassFixture<PositionProgressProbeHost>
{
    private static readonly DateOnly Day = new(2080, 12, 7);
    private ActualWorksProbeData Probe => host.Services.GetRequiredService<ActualWorksProbeData>();

    [Fact]
    public async Task Перезапись_целого_набора_и_коррекция_после_контрольной_сверки()
    {
        var example = await SeedAsync();
        using var editor = await EditorAsync();
        var revisionVersion = await RateMatchFlow.VersionAsync(editor, example.Estimate, example.Revision);
        Publish(example, new EstimateActualWork(new(example.PlanItem, Day, "day", null, 21m), null, "21", false));
        var page = await PageAsync(editor, example.Revision);
        Assert.All(page, row => Assert.Equal(JsonValueKind.Null, row.GetProperty("actual").ValueKind));
        var key = Key(page[0]);
        var address = AllocationUrl(example.Site, key);
        var initial = await ReadAsync(editor.GetAsync(address));
        Assert.DoesNotContain("1234567.89", initial.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("1234567.89", JsonSerializer.Serialize(page), StringComparison.Ordinal);
        var assignments = initial.GetProperty("targets").EnumerateArray().Select(t => t.GetProperty("assignmentId").GetGuid()).ToArray();
        Assert.Equal(2, assignments.Length);
        var one = new[] { new { assignmentId = assignments[0], volume = 12m } };
        var two = new[] { one[0], new { assignmentId = assignments[1], volume = 9m } };
        object Write(object parts) => new { unitId = example.Unit, parts };

        using var denied = await GrantedSignIn.WithPermissionsAsync(host, PlanModule.EstimateRead, PlanModule.EstimateEdit,
            ActualWorksProbeModule.FactsRead);
        Assert.Equal(HttpStatusCode.Forbidden, await PutAsync(denied, address, Version(initial), Write(one)));
        var otherSite = await EstimateSeed.SiteAsync(host, "Другая стройка");
        Assert.Equal(HttpStatusCode.NotFound, (await editor.GetAsync(AllocationUrl(otherSite.Construction, key))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, await PutAsync(editor, AllocationUrl(otherSite.Construction, key),
            Version(initial), Write(one)));
        Assert.Equal(HttpStatusCode.BadRequest, await PutAsync(editor, address, null, Write(one)));
        Assert.Equal(HttpStatusCode.BadRequest, await PutAsync(editor, address, Version(initial),
            new { unitId = Guid.NewGuid(), parts = one }));
        Assert.Equal(HttpStatusCode.NoContent, await PutAsync(editor, address, Version(initial), Write(one)));
        Assert.Equal(HttpStatusCode.Conflict, await PutAsync(editor, address, Version(initial), Write(two)));
        var partial = await ReadAsync(editor.GetAsync(address));
        Assert.Equal(9m, partial.GetProperty("fact").GetProperty("remaining").GetDecimal());
        Assert.Equal(HttpStatusCode.NoContent, await PutAsync(editor, address, Version(partial), Write(two)));
        Assert.Equal([12m, 9m], (await PageAsync(editor, example.Revision)).Select(x => x.GetProperty("actual").GetDecimal()));

        var full = await ReadAsync(editor.GetAsync(address));
        Probe.AfterEstimateRead[example.Site] = () => Publish(example,
            new EstimateActualWork(new(example.PlanItem, Day, "day", null, 15m), null, "15", false));
        Assert.Equal(HttpStatusCode.NoContent, await PutAsync(editor, address, Version(full), Write(two)));
        var stale = await ReadAsync(editor.GetAsync(address));
        Assert.Equal("stale", stale.GetProperty("fact").GetProperty("state").GetString());
        Assert.Equal(15m, stale.GetProperty("fact").GetProperty("remaining").GetDecimal());
        Assert.All(await PageAsync(editor, example.Revision), row => Assert.Equal(JsonValueKind.Null, row.GetProperty("actual").ValueKind));
        Assert.Equal(HttpStatusCode.BadRequest, await PutAsync(editor, address, Version(stale), Write(two)));
        Assert.Equal(HttpStatusCode.NoContent, await PutAsync(editor, address, Version(stale),
            Write(new[] { one[0], new { assignmentId = assignments[1], volume = 3m } })));
        Assert.Equal([12m, 3m], (await PageAsync(editor, example.Revision)).Select(x => x.GetProperty("actual").GetDecimal()));
        Assert.Equal(revisionVersion, await RateMatchFlow.VersionAsync(editor, example.Estimate, example.Revision));
    }

    [Fact]
    public async Task Исчезнувший_факт_виден_до_снятия_устаревших_частей()
    {
        var example = await SeedAsync();
        using var editor = await EditorAsync();
        var work = new EstimateActualWork(new(example.PlanItem, Day, "day", null, 21m), null, "21", false);
        Publish(example, work);
        var path = AllocationUrl(example.Site, Key((await PageAsync(editor, example.Revision))[0]));
        var initial = await ReadAsync(editor.GetAsync(path));
        var target = initial.GetProperty("targets")[0].GetProperty("assignmentId").GetGuid();
        Assert.Equal(HttpStatusCode.NoContent, await PutAsync(editor, path, Version(initial),
            new { unitId = example.Unit, parts = new[] { new { assignmentId = target, volume = 12m } } }));

        Publish(example);
        var stale = await ReadAsync(editor.GetAsync(path));
        Assert.Equal("stale", stale.GetProperty("fact").GetProperty("state").GetString());
        Assert.Single(stale.GetProperty("previous").EnumerateArray());
        Assert.Equal(HttpStatusCode.NoContent, await PutAsync(editor, path, Version(stale),
            new { unitId = example.Unit, parts = Array.Empty<object>() }));
        Assert.Equal(HttpStatusCode.NotFound, (await editor.GetAsync(path)).StatusCode);
        Assert.All(await PageAsync(editor, example.Revision), row =>
        {
            Assert.Empty(row.GetProperty("facts").EnumerateArray());
            Assert.Equal(0m, row.GetProperty("actual").GetDecimal());
        });

        Publish(example, work);
        var returned = await ReadAsync(editor.GetAsync(path));
        Assert.Equal(21m, returned.GetProperty("fact").GetProperty("remaining").GetDecimal());
        Assert.Empty(returned.GetProperty("previous").EnumerateArray());
        Assert.NotEqual(Version(initial), Version(returned));
    }

    [Fact]
    public async Task Удалённая_работа_и_резервная_копия_сохраняют_источник_а_старую_связь_можно_разобрать()
    {
        var example = await SeedAsync();
        using var editor = await EditorAsync();
        var schedule = await ReadAsync(editor.PostAsJsonAsync(Root,
            new { constructionId = example.Site, revisionId = example.Revision, creationKey = Guid.NewGuid(), name = "График" }),
            HttpStatusCode.Created);
        var work = Assert.Single(Works(schedule), row => row.GetProperty("volume").GetDecimal() == 42m);
        var address = new EstimateActualWork(new(example.PlanItem, Day, "day", null, 21m), Id(work), "address", false);
        var orphan = address with { ScheduleWorkId = Guid.NewGuid(), Fingerprint = "orphan", Work = address.Work with { Volume = 8m } };
        Publish(example, address, orphan);

        Assert.Equal(HttpStatusCode.NoContent, (await editor.SendAsync(AssignmentWorld.Versioned(
            HttpMethod.Delete, WorkUrl(schedule, work), Version(work), null))).StatusCode);
        var rows = await PageAsync(editor, example.Revision);
        Assert.Equal(21m, rows[0].GetProperty("actual").GetDecimal());
        Assert.Equal(50m, rows[0].GetProperty("percent").GetDecimal());
        var path = AllocationUrl(example.Site, Key(rows[1]));
        var orphanView = await ReadAsync(editor.GetAsync(path));
        Assert.Equal("missing-source", orphanView.GetProperty("fact").GetProperty("state").GetString());
        var target = orphanView.GetProperty("targets")[1].GetProperty("assignmentId").GetGuid();
        Assert.Equal(HttpStatusCode.NoContent, await PutAsync(editor, path, Version(orphanView),
            new { unitId = example.Unit, parts = new[] { new { assignmentId = target, volume = 8m } } }));

        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PlanDbContext>();
        var core = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var backup = scope.ServiceProvider.GetRequiredService<IModuleSchemaBackup>();
        BackupModuleSchema[] snapshots;
        await using (var snapshot = await core.Database.BeginTransactionAsync())
        {
            snapshots = await backup.ReadAsync(snapshot.GetDbTransaction(), [], default);
            await snapshot.CommitAsync();
        }
        await db.Database.ExecuteSqlAsync($"DELETE FROM plan.schedule_work_history WHERE work_id = {Id(work)}");
        await db.Database.ExecuteSqlAsync($"DELETE FROM plan.position_fact_allocations WHERE construction_id = {example.Site}");
        await using (var restore = await core.Database.BeginTransactionAsync())
        {
            Assert.Single((await backup.RestoreAsync(snapshots, restore.GetDbTransaction(), [], default)).Restored);
            await restore.CommitAsync();
        }
        Assert.Equal([21m, 8m], (await PageAsync(editor, example.Revision)).Select(x => x.GetProperty("actual").GetDecimal()));

        // История источника восстановилась позже ручной сверки. Один и тот же вклад пересчитан только по ней.
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO plan.schedule_work_history
                (work_id, construction_id, plan_item_id, section_id, unit_id, revision_id, row_id, assignment_id)
            SELECT {orphan.ScheduleWorkId}, construction_id, plan_item_id, section_id, unit_id, revision_id, row_id, assignment_id
            FROM plan.schedule_work_history WHERE work_id = {Id(work)}
            """);
        Assert.Equal([29m, 0m], (await PageAsync(editor, example.Revision)).Select(x => x.GetProperty("actual").GetDecimal()));

        var type = await EstimateSeed.ClassifierAsync(host);
        var manual = await ReadAsync(editor.PostAsJsonAsync($"{ScheduleUrl(schedule)}/works",
            new { workTypeId = type.WorkType, work = new { volume = 15m } }));
        Publish(example, address, orphan, new EstimateActualWork(address.Work with { Volume = 15m }, Id(manual), "manual", false));
        Assert.Equal([29m, 0m], (await PageAsync(editor, example.Revision)).Select(x => x.GetProperty("actual").GetDecimal()));

        var oldRows = await RateMatchFlow.RowsAsync(editor, example.Revision);
        Assert.Equal([0.42m, 0.18m], oldRows.Select(row => row.GetProperty("sourceVolume").GetDecimal()));
        var copy = await EstimateSeed.RevisionAsync(host, example.Estimate,
            await EstimateSeed.MatchedRowAsync(host, example.Area, 42m, "Рамы в новой редакции"));
        var estimateUrl = $"/api/plan/estimates/{example.Estimate}";
        var estimate = await ReadAsync(editor.GetAsync(estimateUrl));
        await ReadAsync(editor.SendAsync(AssignmentWorld.Versioned(HttpMethod.Post,
            $"{estimateUrl}/current-revision", Version(estimate), new { revisionId = copy.Id })));
        Assert.Equal(0m, Assert.Single(await PageAsync(editor, copy.Id)).GetProperty("actual").GetDecimal());
        Assert.Equal([29m, 0m], (await PageAsync(editor, example.Revision)).Select(x => x.GetProperty("actual").GetDecimal()));
    }

    [Fact]
    public async Task Автозачёт_учитывает_прочие_сметы_историю_и_точный_раздел()
    {
        var example = await SeedAsync(twoRows: false);
        using var editor = await EditorAsync();
        var row = await EstimateSeed.MatchedRowAsync(host, example.Area, 18m, "Другой сметный источник");
        Publish(example, new(new(example.PlanItem, Day, "day", null, 21m), null, "unique", false),
            new(new(row.PlanItemId!.Value, Day, "day", example.Area.Section, 10m), null, "other-section", false));
        Assert.Equal(21m, Assert.Single(await PageAsync(editor, example.Revision)).GetProperty("actual").GetDecimal());

        var extra = await EstimateSeed.EstimateAsync(host, example.Site, "Дополнительная", EstimateKind.Additional);
        var otherRevision = await EstimateSeed.RevisionAsync(host, extra, row);
        Assert.Equal(JsonValueKind.Null, Assert.Single(await PageAsync(editor, example.Revision)).GetProperty("actual").ValueKind);
        Assert.Equal(JsonValueKind.Null, Assert.Single(await PageAsync(editor, otherRevision.Id)).GetProperty("actual").ValueKind);
        var next = await EstimateSeed.RevisionAsync(host, example.Estimate, row with { Name = "Новая редакция" });
        Assert.Equal(JsonValueKind.Null, Assert.Single(await PageAsync(editor, next.Id)).GetProperty("actual").ValueKind);
    }

    [Fact]
    public async Task Адресный_факт_дополнительной_работы_не_меняет_выполнение_сметы()
    {
        var area = await EstimateSeed.SiteAsync(host);
        var estimate = await EstimateSeed.EstimateAsync(host, area.Construction);
        var main = await EstimateSeed.MatchedRowAsync(host, area, 42m, "Профиль");
        var classifier = await EstimateSeed.ClassifierAsync(host);
        using var scope = host.Services.CreateScope();
        var unit = await scope.ServiceProvider.GetRequiredService<IDomainObjectRepository>().GetByIdAsync(classifier.Unit);
        var type = await new WorkTypeSeed(host).RecordAsync(classifier.WorkTypeClass, "Крепление",
            WorkTypeSeed.WorkTypeData($"КР-{Guid.NewGuid():N}", "Крепление", unit!));
        var secondaryItem = await EstimateSeed.PlanItemAsync(host, area, type.Id);
        var revision = await EstimateSeed.RevisionAsync(host, estimate, main with
        {
            Assignments = [new(main.WorkTypeId!.Value, classifier.Unit, true, null, 42m, main.PlanItemId, true),
                new(type.Id, classifier.Unit, false, null, 18m, secondaryItem, true)],
        });
        using var editor = await EditorAsync();
        var schedule = await ReadAsync(editor.PostAsJsonAsync(Root,
            new { constructionId = area.Construction, revisionId = revision.Id, creationKey = Guid.NewGuid(), name = "График" }),
            HttpStatusCode.Created);
        var works = Works(schedule);
        EstimateActualWork Actual(int plan, decimal volume)
        {
            var work = Assert.Single(works, w => w.GetProperty("volume").GetDecimal() == plan);
            return new(new(work.GetProperty("planItemId").GetGuid(), Day, "day", null, volume), Id(work), "address", false);
        }

        Probe.EstimateFacts[area.Construction] = new([Actual(42, 21m), Actual(18, 18m)],
            new(new(area.Construction, null, null), 0, 0, [], 0, 0));
        var row = Assert.Single(await PageAsync(editor, revision.Id));
        Assert.Equal(42m, row.GetProperty("plan").GetDecimal());
        Assert.Equal(21m, row.GetProperty("actual").GetDecimal());
        Assert.Equal(50m, row.GetProperty("percent").GetDecimal());
    }

    private async Task<Example> SeedAsync(bool twoRows = true)
    {
        var area = await EstimateSeed.SiteAsync(host);
        var id = await EstimateSeed.EstimateAsync(host, area.Construction);
        var first = await EstimateSeed.MatchedRowAsync(host, area, 42m, "Рамы") with { Total = 1234567.89m };
        var revision = await EstimateSeed.RevisionAsync(host, id, twoRows
            ? [first, first with { Name = "Кронштейны", SourceVolume = 0.18m, Volume = 18m }] : [first]);
        using var scope = host.Services.CreateScope();
        var port = scope.ServiceProvider.GetRequiredService<IModulePlanItems>();
        var position = await port.FindOrCreateAsync(new(first.WorkTypeId!.Value, area.Construction, null, first.UnitId!.Value));
        return new(area, id, revision.Id, position.Item!.Id, first.UnitId.Value);
    }

    private void Publish(Example example, params EstimateActualWork[] facts) =>
        Probe.EstimateFacts[example.Site] = new(facts, new(new(example.Site, null, null), 0, 0, [], 0, 0));

    private Task<HttpClient> EditorAsync() => GrantedSignIn.WithPermissionsAsync(host, PlanModule.EstimateRead,
        PlanModule.EstimateEdit, PlanModule.ScheduleRead, PlanModule.ScheduleEdit,
        ActualWorksProbeModule.FactsRead, ActualWorksProbeModule.WorkAccess);

    private static async Task<JsonElement[]> PageAsync(HttpClient client, Guid revision) =>
        [.. (await ReadAsync(client.GetAsync($"/api/plan/revisions/{revision}/position-progress")))
            .GetProperty("items").EnumerateArray()];

    private static string Key(JsonElement row) => Assert.Single(row.GetProperty("facts").EnumerateArray()).GetProperty("key").GetString()!;
    private static string AllocationUrl(Guid site, string key) => $"/api/plan/constructions/{site}/position-progress/allocations/{key}";

    private static async Task<HttpStatusCode> PutAsync(HttpClient client, string path, string? seen, object body)
    {
        using var reply = await client.SendAsync(AssignmentWorld.Versioned(HttpMethod.Put, path, seen, body));
        return reply.StatusCode;
    }

    private sealed record Example(EstimateSeed.Site Area, Guid Estimate, Guid Revision, Guid PlanItem, Guid Unit)
    {
        public Guid Site => Area.Construction;
    }
}

public sealed class PositionProgressProbeHost : ScheduleFactProbeHost
{
    protected override string DatabaseSuffix => "position_progress";
}
