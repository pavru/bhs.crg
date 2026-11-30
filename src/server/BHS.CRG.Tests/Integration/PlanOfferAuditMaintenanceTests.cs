using System.Data.Common;
using System.IO.Compression;
using System.Text.Json;
using BHS.CRG.Application.Backup;
using BHS.CRG.Application.Common;
using BHS.CRG.Domain.Activity;
using BHS.CRG.Domain.Common;
using BHS.CRG.Infrastructure.Backup;
using BHS.CRG.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace BHS.CRG.Tests.Integration;

public class PlanOfferAuditMaintenanceTests(PlanOfferAuditCoreHost host) : IClassFixture<PlanOfferAuditCoreHost>
{
    private const string Removed = "денежная деталь удалена";
    private const string Marker = "9\u00a0876\u00a0543,21";
    private const string SafeHeader = "дата 30.11.2026; НДС on-top 19.5 %";
    private const string PriceSource = "цены на 01.11.2026";
    private static readonly DateTimeOffset Time = new(2026, 11, 30, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Старт_без_Plan_переносит_все_шесть_форм_и_сохраняет_остальные_поля()
    {
        await host.ResetDatabaseAsync();
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var name = "Группа «К»\n», редакция 7; строк 8; итого 3,45";
        var estimate = $"смета «{name}», редакция 11; строк 6";
        const string markups = "разделов со своей: 3; строк со своей: 19";
        (ActivityRecord Old, string? Before, string? After)[] cases =
        [
            (Record("created", null, $"{estimate}; итого -{Marker}"), null, $"{estimate}; итого {Removed}"),
            (Record("created-from-pricelist", null, $"{PriceSource}; строк 12; итого 0,00"),
                null, $"{PriceSource}; строк 12; итого {Removed}"),
            (Record("repriced-from-pricelist", null, $"{PriceSource}; изменено строк: 2; итого 2\u202f555,55"),
                null, $"{PriceSource}; изменено строк: 2; итого {Removed}"),
            (Record("changed", $"дата 29.11.2026; НДС none; итого 1 234,56", $"{SafeHeader}; итого {Marker}"),
                $"дата 29.11.2026; НДС none; итого {Removed}", $"{SafeHeader}; итого {Removed}"),
            (Record("markups", $"наценка -12.75 %; {markups}; итого 0,01", $"наценка 2.25 %; {markups}; итого {Marker}"),
                $"наценка {Removed} %; {markups}; итого {Removed}", $"наценка {Removed} %; {markups}; итого {Removed}"),
            (Record("deleted", $"итого {Marker}", null), $"итого {Removed}", null),
            (Record("sent", null, $"«итого {Marker}»"), null, $"«итого {Marker}»"),
            (Record("work.report.accepted", null, $"{estimate}; итого {Marker}"), null, $"{estimate}; итого {Marker}"),
        ];
        db.AddRange(cases.Select(c => c.Old));
        await db.SaveChangesAsync();
        await db.GetService<IMigrator>().MigrateAsync("20261129013144_InstanceIdentity");

        using var restarted = host.WithWebHostBuilder(_ => { });
        _ = restarted.Services;
        Assert.Contains("20261130000000_PlanOfferAuditRollbackBarrier", await db.Database.GetAppliedMigrationsAsync());
        var ids = cases.Select(c => c.Old.Id).ToArray();
        var actual = await db.ActivityRecords.AsNoTracking().Where(row => ids.Contains(row.Id)).ToDictionaryAsync(row => row.Id);
        foreach (var (old, before, after) in cases)
        {
            var row = actual[old.Id];
            Assert.Equal(before, row.Before);
            Assert.Equal(after, row.After);
            Assert.Equal(Metadata(old), Metadata(row));
        }
        await PlanOfferAuditMaintenance.AtStartupAsync(db, NullLogger.Instance, default);
        var afterRepeat = await db.ActivityRecords.AsNoTracking()
            .Where(row => ids.Contains(row.Id)).ToDictionaryAsync(row => row.Id);
        Assert.Equal(actual.Values.OrderBy(row => row.Id).Select(row => JsonSerializer.Serialize(row)),
            afterRepeat.Values.OrderBy(row => row.Id).Select(row => JsonSerializer.Serialize(row)));

        db.Entry(cases[0].Old).Property(row => row.After).CurrentValue = "попытка правки";
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
    }

    [Theory]
    [InlineData("deleted", null, "итого 9 876,54", "Before")]
    [InlineData("deleted", "итого 9 876,54; примечание", null, "Before")]
    [InlineData("created-from-pricelist", null, "цены на 31.02.2026; строк 1; итого 9 876,54", "After")]
    [InlineData("created-from-pricelist", null, "КП v1; версия 1; произвольный текст", "After")]
    [InlineData("changed", "КП v1; версия 1; до правки", SafeHeader + "; итого 9 876,54", "Before/After")]
    public async Task Старт_и_восстановление_останавливаются_на_неизвестной_форме(
        string action, string? before, string? after, string side)
    {
        await host.ResetDatabaseAsync();
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var ignored = Record(action, before, after);
        using var copy = Archive(Manifest(BackupRow(ignored)), includeBlob: true);
        var backup = scope.ServiceProvider.GetRequiredService<BackupService>();
        var blob = scope.ServiceProvider.GetRequiredService<IBlobStorage>();
        var archiveError = await Assert.ThrowsAsync<ConflictException>(() => backup.ImportAsync(copy));
        Check("манифест", archiveError);
        Assert.False(await db.ActivityRecords.AnyAsync(row => row.Id == ignored.Id));

        var known = Record("deleted", $"итого {Marker}", null);
        db.AddRange(known, ignored);
        await db.SaveChangesAsync();
        using var cleanCopy = Archive(Manifest(), includeBlob: true);
        Check("база", await Assert.ThrowsAsync<ConflictException>(() => backup.ImportAsync(cleanCopy)));
        Assert.Null(await blob.GetSizeAsync("plan33-refused.txt"));
        using var restarted = host.WithWebHostBuilder(_ => { });
        var error = Xunit.Record.Exception(() => _ = restarted.Services);
        Assert.NotNull(error);
        Check("база", error);
        Assert.Equal(before, (await db.ActivityRecords.AsNoTracking().SingleAsync(row => row.Id == ignored.Id)).Before);
        Assert.Equal($"итого {Marker}", (await db.ActivityRecords.AsNoTracking().SingleAsync(row => row.Id == known.Id)).Before);

        void Check(string source, Exception failure)
        {
            var diagnostic = failure.ToString();
            Assert.Contains(source, diagnostic);
            Assert.Contains(ignored.Action, diagnostic);
            Assert.Contains(ignored.Id.ToString(), diagnostic);
            Assert.Contains(side, diagnostic);
            Assert.DoesNotContain("9 876,54", diagnostic);
            Assert.DoesNotContain("произвольный текст", diagnostic);
        }
    }

    [Fact]
    public async Task После_прерывания_следующий_старт_завершает_обработку_страниц()
    {
        await host.ResetDatabaseAsync();
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var rows = Enumerable.Range(0, 520).Select(_ => Record("deleted", $"итого {Marker}", null)).ToArray();
        db.AddRange(rows);
        await db.SaveChangesAsync();

        await using var interruptedDb = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(host.ConnectionString).AddInterceptors(new InterruptSecondPage()).Options);
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            PlanOfferAuditMaintenance.AtStartupAsync(interruptedDb, NullLogger.Instance, default));
        var ids = rows.Select(row => row.Id).ToArray();
        var selected = db.ActivityRecords.AsNoTracking().Where(row => ids.Contains(row.Id));
        Assert.Equal(256, await selected.CountAsync(row => row.Before == $"итого {Removed}"));
        Assert.Equal(264, await selected.CountAsync(row => row.Before == $"итого {Marker}"));

        await PlanOfferAuditMaintenance.AtStartupAsync(db, NullLogger.Instance, default);
        Assert.Equal(rows.Length, await selected.CountAsync(row => row.Before == $"итого {Removed}"));
    }

    [Fact]
    public async Task Старая_копия_сохраняет_местный_факт_и_добавляет_новый_без_суммы()
    {
        await host.ResetDatabaseAsync();
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var service = scope.ServiceProvider.GetRequiredService<BackupService>();
        var local = Record("deleted", $"итого {Marker}", null);
        var current = Record("deleted", "КП v1; версия 1; черновик; основание: смета; строк 2", null);
        var fresh = Record("created-from-pricelist", null, $"{PriceSource}; строк 12; итого {Marker}");
        var noSection = Record("deleted", $"итого {Marker}", null);
        db.AddRange(local, current, noSection);
        await db.SaveChangesAsync();
        using (var emptyCopy = Archive(Manifest()))
            Assert.True((await service.ImportAsync(emptyCopy)).Success);

        var secondLocal = Record("deleted", $"итого {Marker}", null);
        db.Add(secondLocal);
        await db.SaveChangesAsync();
        using var copy = Archive(Manifest(BackupRow(secondLocal) with { ActorName = "Автор из копии" },
            BackupRow(current) with { Before = "итого 123,45" }, BackupRow(fresh)));
        var original = copy.ToArray();
        for (var repeat = 0; repeat < 2; repeat++)
        {
            copy.Position = 0;
            var report = await service.ImportAsync(copy);
            Assert.True(report.Success, string.Join(Environment.NewLine, report.Warnings));
        }

        Assert.Equal(original, copy.ToArray());
        var exported = await service.ExportAsync(BackupScope.Full);
        await using var exportedStream = exported.ZipStream;
        using var zip = new ZipArchive(exportedStream, ZipArchiveMode.Read);
        await using var entry = zip.GetEntry("manifest.json")!.Open();
        var manifest = (await JsonSerializer.DeserializeAsync<BackupManifest>(entry))!;
        var log = manifest.ActivityLog!.ToDictionary(a => a.Id);
        foreach (var old in new[] { local, noSection, secondLocal })
            Assert.Equal(BackupRow(old) with { Before = $"итого {Removed}" }, log[old.Id]);
        Assert.Equal(BackupRow(current), log[current.Id]);
        Assert.Equal(BackupRow(fresh) with { After = $"{PriceSource}; строк 12; итого {Removed}" }, log[fresh.Id]);
    }

    [Fact]
    public async Task Ошибка_после_обработки_откатывает_локальное_изменение_аудита()
    {
        await host.ResetDatabaseAsync();
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var service = scope.ServiceProvider.GetRequiredService<BackupService>();
        var local = Record("deleted", $"итого {Marker}", null);
        var duplicate = BackupRow(Record("deleted", $"итого {Marker}", null));
        db.Add(local);
        await db.SaveChangesAsync();
        using var copy = Archive(Manifest(duplicate, duplicate));
        var result = await service.ImportAsync(copy);
        Assert.False(result.Success);
        var unchanged = await db.ActivityRecords.AsNoTracking().SingleAsync(row => row.Id == local.Id);
        Assert.Equal(BackupRow(local), BackupRow(unchanged));
        Assert.False(await db.ActivityRecords.AnyAsync(row => row.Id == duplicate.Id));
    }

    private static ActivityRecord Record(string action, string? before, string? after) =>
        ActivityRecord.Create(action.Contains('.') ? action : $"plan.offer.{action}", Guid.NewGuid(), "Местный автор",
            Guid.NewGuid().ToString(), "Цель", before, after, occurredAt: Time, sessionId: Guid.NewGuid(),
            seriesHead: false, channel: ActivityChannel.Mcp);

    private static BackupActivityRecord BackupRow(ActivityRecord row) =>
        new(row.Id, row.OccurredAt, row.Action, row.ActorId, row.ActorName, row.TargetId, row.TargetLabel,
            row.Before, row.After, row.SessionId, row.SeriesHead, row.Channel);

    private static BackupActivityRecord Metadata(ActivityRecord row) => BackupRow(row) with { Before = null, After = null };

    private static BackupManifest Manifest(params BackupActivityRecord[] rows) =>
        new(BackupService.CurrentSchemaVersion, "2.143.3", Time, [], [], [], [], ActivityLog: rows.Length > 0 ? rows : null);

    private static MemoryStream Archive(BackupManifest manifest, bool includeBlob = false)
    {
        var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var entry = zip.CreateEntry("manifest.json").Open()) JsonSerializer.Serialize(entry, manifest);
            if (includeBlob)
            {
                using var file = zip.CreateEntry("blobs/plan33-refused.txt").Open();
                file.WriteByte(1);
            }
        }
        stream.Position = 0;
        return stream;
    }

    private sealed class InterruptSecondPage : DbCommandInterceptor
    {
        private int _updates;

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.StartsWith("UPDATE activity_log", StringComparison.Ordinal) && ++_updates == 257)
                throw new OperationCanceledException();
            return ValueTask.FromResult(result);
        }
    }
}

public sealed class PlanOfferAuditCoreHost : ModuleOnlyHost
{
    protected override string ModuleCode => "id";
    protected override string DatabaseSuffix => "plan33core";
}
