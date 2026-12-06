using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using BHS.CRG.Application.Backup;
using BHS.CRG.Application.Common;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Modules.Plan;
using BHS.CRG.Modules.Plan.Data;
using BHS.CRG.Tests.Integration;
using BHS.CRG.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using static BHS.CRG.Tests.Plan.OfferDerivativeScenario;
using static BHS.CRG.Tests.Plan.ScheduleScenario;

namespace BHS.CRG.Tests.Plan;

public sealed class EstimateAssignmentsMigrationTests
{
    [Fact]
    public async Task Перенос_сохраняет_рабочий_объём_и_задачи_графика_с_их_связью()
    {
        await using var host = new AssignmentsMigrationHost();
        await host.InitializeAsync();
        var site = await EstimateSeed.SiteAsync(host);
        var estimate = await EstimateSeed.EstimateAsync(host, site.Construction);
        var mapped = await EstimateSeed.MatchedRowAsync(host, site, 1200m);
        var revision = await EstimateSeed.RevisionAsync(host, estimate, mapped,
            mapped with { Name = "Вторая работа", SourceVolume = 0m, Volume = 0m },
            new EstimateRowDraft("Ждёт сопоставления"),
            new EstimateRowDraft("Материал", Kind: EstimateRowKind.Material));
        using var editor = await GrantedSignIn.WithPermissionsAsync(host, PlanModule.ScheduleRead, PlanModule.ScheduleEdit,
            PlanModule.EstimateRead, PlanModule.EstimateEdit);
        var schedule = await ReadAsync(editor.PostAsJsonAsync(Root,
            new { constructionId = site.Construction, revisionId = revision.Id, creationKey = Guid.NewGuid(), name = "До обновления" }),
            HttpStatusCode.Created);
        var works = Works(schedule);
        Assert.Equal(2, works.Length);
        var link = await ReadAsync(editor.PostAsJsonAsync($"{ScheduleUrl(schedule)}/links", Link(works[0], works[1])),
            HttpStatusCode.Created);

        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PlanDbContext>();
        var migrations = db.Database.GetMigrations().ToArray();
        var at = Array.FindIndex(migrations, id => id.EndsWith("_EstimateWorkAssignments", StringComparison.Ordinal));
        Assert.True(at > 0);
        var migrator = db.GetService<IMigrator>();

        // Схема со старыми колонками и данными восстановлена из копии. Два запуска дают те же ID, объём и связи.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            await migrator.MigrateAsync(migrations[at - 1]);
            await migrator.MigrateAsync();
            var assignments = await db.Database.SqlQuery<StoredAssignment>($"""
                SELECT id AS "Id", row_id AS "RowId", is_primary AS "IsPrimary", mode AS "Mode", factor AS "Factor",
                    volume AS "Volume", plan_item_id AS "PlanItemId"
                FROM plan.estimate_work_assignments
                """).OrderBy(x => x.Volume).ToArrayAsync();
            Assert.Collection(assignments, x => Assert.Equal(0m, x.Volume), x => Assert.Equal(1200m, x.Volume));
            Assert.All(assignments, x =>
            {
                Assert.Equal(x.RowId, x.Id);
                Assert.True(x.IsPrimary);
                Assert.Equal("Factor", x.Mode);
                Assert.Equal(100m, x.Factor);
                Assert.Equal(mapped.PlanItemId, x.PlanItemId);
            });
            var stored = await db.Database.SqlQuery<StoredWork>($"""
                SELECT id AS "Id", source_row_id AS "SourceRowId", source_assignment_id AS "SourceAssignmentId"
                FROM plan.schedule_works WHERE schedule_id = {Id(schedule)}
                """).ToArrayAsync();
            Assert.Equal(works.Select(Id).Order(), stored.Select(w => w.Id).Order());
            Assert.All(stored, w => Assert.Equal(w.SourceRowId, w.SourceAssignmentId));
            var view = await ReadAsync(editor.GetAsync(ScheduleUrl(schedule)));
            Assert.Equal(Id(link), Id(Assert.Single(view.GetProperty("links").EnumerateArray())));
        }
        Assert.False(db.Database.HasPendingModelChanges());

        var core = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var backup = scope.ServiceProvider.GetRequiredService<IModuleSchemaBackup>();
        BackupModuleSchema[] snapshots;
        await using (var snapshot = await core.Database.BeginTransactionAsync())
        {
            snapshots = await backup.ReadAsync(snapshot.GetDbTransaction(), [], default);
            await snapshot.CommitAsync();
        }
        var savedPlan = Assert.Single(snapshots);
        var oldCopy = savedPlan with
        {
            Tables = [.. savedPlan.Tables.Where(t => t.Table != "estimate_work_assignments").Select(table =>
                table.Table == "schedule_works"
                    ? table with { Rows = [.. table.Rows.Select(WithoutAssignment)] }
                    : table)],
        };
        await db.Database.ExecuteSqlAsync($"DELETE FROM plan.schedules WHERE id = {Id(schedule)}");
        await db.Database.ExecuteSqlAsync($"UPDATE plan.estimates SET current_revision_id = NULL WHERE id = {estimate}");
        await db.Database.ExecuteSqlAsync($"DELETE FROM plan.estimate_revisions WHERE id = {revision.Id}");
        await db.Database.ExecuteSqlAsync($"DELETE FROM plan.estimates WHERE id = {estimate}");
        for (var attempt = 0; attempt < 2; attempt++)
        {
            await using var restoring = await core.Database.BeginTransactionAsync();
            var report = await backup.RestoreAsync([oldCopy], restoring.GetDbTransaction(), [], default);
            Assert.Single(report.Restored);
            await restoring.CommitAsync();
        }
        var recovered = await ReadAsync(editor.GetAsync(ScheduleUrl(schedule)));
        Assert.Equal(works.Select(Id).Order(), Works(recovered).Select(Id).Order());
        Assert.All(Works(recovered), work => Assert.Equal(
            GuidOrNull(work, "sourceRowId"), GuidOrNull(work, "sourceAssignmentId")));
        Assert.Equal(Id(link), Id(Assert.Single(recovered.GetProperty("links").EnumerateArray())));

        await RestoreOverChangedSetAsync(host, editor, core, db, backup, site, mapped);
    }

    private static async Task RestoreOverChangedSetAsync(AssignmentsMigrationHost host, HttpClient editor, AppDbContext core,
        PlanDbContext db, IModuleSchemaBackup backup, EstimateSeed.Site site, EstimateRowDraft mapped)
    {
        var classifier = await EstimateSeed.ClassifierAsync(host);
        using var services = host.Services.CreateScope();
        var pieces = await services.ServiceProvider.GetRequiredService<IDomainObjectRepository>().GetByIdAsync(classifier.Piece);
        var other = await new WorkTypeSeed(host).RecordAsync(classifier.WorkTypeClass, "Покрытие",
            WorkTypeSeed.WorkTypeData($"ПОК-{Guid.NewGuid():N}", "Покрытие", pieces!));
        var estimate = await EstimateSeed.EstimateAsync(host, site.Construction);
        var revision = await EstimateSeed.RevisionAsync(host, estimate, mapped);
        var row = Id(Assert.Single(await RateMatchFlow.RowsAsync(editor, revision.Id)));
        var key = RateMatchKey.Of(RateMatchFlow.UniqueCode(), null)!;
        var memory = RateMatch.Create(key, new(mapped.WorkTypeId!.Value, mapped.UnitId!.Value, 100m, "100 м"), null, null);
        db.RateMatches.Add(memory);
        await db.SaveChangesAsync();

        BackupModuleSchema saved;
        await using (var reading = await core.Database.BeginTransactionAsync())
        {
            saved = Assert.Single(await backup.ReadAsync(reading.GetDbTransaction(), [], default));
            await reading.CommitAsync();
        }

        var changed = await ReadAsync(editor.SendAsync(RateMatchFlow.MatchRow(revision.Id, row,
            await RateMatchFlow.VersionAsync(editor, estimate, revision.Id), new { assignments = new object[]
            {
                new { workTypeId = mapped.WorkTypeId, isPrimary = false, mode = "factor", factor = 100m },
                new { workTypeId = other.Id, unitId = classifier.Piece, isPrimary = true, mode = "factor", factor = 2m },
            }, remember = false })));
        var newer = Id(Assert.Single(changed.GetProperty("row").GetProperty("assignments").EnumerateArray(),
            x => x.GetProperty("workTypeId").GetGuid() == other.Id));

        memory.Point(key.RateCode, new(other.Id, classifier.Piece, 2m, "шт",
            [new(other.Id, classifier.Piece, true, 2m), new(mapped.WorkTypeId.Value, mapped.UnitId.Value, false, 50m)]), null, null);
        await db.SaveChangesAsync();
        saved = saved with { Tables = [.. saved.Tables.Select(table => table.Table == "rate_matches"
            ? table with { Rows = [.. table.Rows.Select(r => WithoutProperty(r, "assignment_template"))] }
            : table)] };
        for (var attempt = 0; attempt < 2; attempt++)
        {
            await using var restoring = await core.Database.BeginTransactionAsync();
            await backup.RestoreAsync([saved], restoring.GetDbTransaction(), [], default);
            await restoring.CommitAsync();
        }

        var recovered = Assert.Single(await RateMatchFlow.RowsAsync(editor, revision.Id));
        var assignments = recovered.GetProperty("assignments").EnumerateArray().ToArray();
        Assert.Equal(2, assignments.Length);
        Assert.Equal(row, Id(Assert.Single(assignments, x => x.GetProperty("isPrimary").GetBoolean())));
        Assert.Contains(assignments, x => Id(x) == newer && !x.GetProperty("isPrimary").GetBoolean());
        Assert.Equal(mapped.WorkTypeId, recovered.GetProperty("workTypeId").GetGuid());
        var restoredMemory = await db.RateMatches.AsNoTracking().SingleAsync(m => m.Id == memory.Id);
        Assert.Null(restoredMemory.Value.Assignments);
        Assert.Equal(mapped.WorkTypeId, restoredMemory.WorkTypeId);
        Assert.Equal("100 м", restoredMemory.SourceUnit);
        Assert.Equal(100m, restoredMemory.Factor);
    }

    private static JsonElement WithoutAssignment(JsonElement work) => WithoutProperty(work, "source_assignment_id");

    private static JsonElement WithoutProperty(JsonElement row, string property)
    {
        var record = JsonNode.Parse(row.GetRawText())!.AsObject();
        record.Remove(property);
        return JsonSerializer.SerializeToElement(record);
    }

    public sealed record StoredAssignment(Guid Id, Guid RowId, bool IsPrimary, string Mode,
        decimal? Factor, decimal? Volume, Guid? PlanItemId);

    public sealed record StoredWork(Guid Id, Guid? SourceRowId, Guid? SourceAssignmentId);

    private sealed class AssignmentsMigrationHost : ModuleOnlyHost
    {
        protected override string ModuleCode => "plan";
        protected override string DatabaseSuffix => "plan_assignments_migr";
        protected override IReadOnlyList<string> SchemasDroppedBeforeStart => ["plan", "public"];
    }
}
