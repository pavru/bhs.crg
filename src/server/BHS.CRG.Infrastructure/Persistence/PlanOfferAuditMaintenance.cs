using BHS.CRG.Application.Backup;
using BHS.CRG.Domain.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BHS.CRG.Infrastructure.Persistence;

/// <summary>Адресная обработка аудита КП на старте и в транзакции восстановления.</summary>
public static class PlanOfferAuditMaintenance
{
    internal const int BatchSize = 256;

    public static async Task AtStartupAsync(AppDbContext db, ILogger logger, CancellationToken ct)
    {
        // StartupTasks уже держит DatabaseStartupLock на всё время обработки.
        if (!await InspectAsync(db, requireClean: false, ct)) return;

        var updated = 0;
        var offset = 0;
        await foreach (var batch in BatchesAsync(db, ct))
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            updated += await ApplyBatchAsync(db, batch, offset, ct);
            await transaction.CommitAsync(ct);
            offset += batch.Count;
        }

        await InspectAsync(db, requireClean: true, ct);
        logger.LogInformation("Обслуживание аудита КП Plan v1: обновлено {Count} записей", updated);
    }

    internal static BackupActivityRecord[] FromBackup(BackupActivityRecord[] records)
    {
        BackupActivityRecord[]? updated = null;
        for (var index = 0; index < records.Length; index++)
        {
            var record = records[index];
            var result = Read("манифест", record.Id, record.Action, record.Before, record.After, index + 1);
            if (!result.Changed) continue;
            updated ??= (BackupActivityRecord[])records.Clone();
            updated[index] = record with { Before = result.Before, After = result.After };
        }
        return updated ?? records;
    }

    internal static Task ValidateLocalAsync(AppDbContext db, CancellationToken ct) =>
        InspectAsync(db, requireClean: false, ct);

    internal static async Task<int> DuringRestoreAsync(AppDbContext db, CancellationToken ct)
    {
        var updated = 0;
        var offset = 0;
        await foreach (var batch in BatchesAsync(db, ct))
        {
            updated += await ApplyBatchAsync(db, batch, offset, ct);
            offset += batch.Count;
        }
        return updated;
    }

    private static async Task<bool> InspectAsync(AppDbContext db, bool requireClean, CancellationToken ct)
    {
        var checkedCount = 0;
        var legacy = false;
        await foreach (var batch in BatchesAsync(db, ct))
        {
            foreach (var row in batch)
            {
                var result = Read("база", row.Id, row.Action, row.Before, row.After, ++checkedCount);
                if (result.Changed && requireClean)
                    throw Refusal("база", row.Id, row.Action, "Before/After: остался прежний формат", checkedCount);
                legacy |= result.Changed;
            }
        }
        return legacy;
    }

    private static async Task<int> ApplyBatchAsync(AppDbContext db, List<Row> batch, int position, CancellationToken ct)
    {
        var updated = 0;
        foreach (var row in batch)
        {
            var result = Read("база", row.Id, row.Action, row.Before, row.After, ++position);
            if (!result.Changed) continue;

            var count = await db.ActivityRecords.Where(a => a.Id == row.Id && a.Action == row.Action
                    && a.Before == row.Before && a.After == row.After)
                .ExecuteUpdateAsync(set => set
                    .SetProperty(a => a.Before, result.Before)
                    .SetProperty(a => a.After, result.After), ct);
            if (count != 1)
                throw Refusal("база", row.Id, row.Action, "Before/After: запись изменилась во время обработки", position);
            updated++;
        }
        return updated;
    }

    private static async IAsyncEnumerable<List<Row>> BatchesAsync(AppDbContext db,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var query = db.ActivityRecords.Where(a => PlanOfferAuditPayload.Actions.Contains(a.Action));
        Guid? last = null;
        while (true)
        {
            var page = last is { } id ? query.Where(a => a.Id.CompareTo(id) > 0) : query;
            var batch = await page.OrderBy(a => a.Id).Take(BatchSize)
                .Select(a => new Row(a.Id, a.Action, a.Before, a.After)).ToListAsync(ct);
            if (batch.Count == 0) yield break;

            yield return batch;
            last = batch[^1].Id;
            if (batch.Count < BatchSize) yield break;
        }
    }

    private static PlanOfferAuditPayload.Result Read(string source, Guid id, string action, string? before,
        string? after, int position)
    {
        var result = PlanOfferAuditPayload.Read(action, before, after);
        if (result.Error is { } error) throw Refusal(source, id, action, error, position);
        return result;
    }

    private static ConflictException Refusal(string source, Guid id, string action, string reason, int position) =>
        new($"Обслуживание аудита КП Plan остановлено. Источник: {source}. Действие: {action}. " +
            $"ID: {id:D}. Причина: {reason}. Проверяемая запись: {position}.");

    private sealed record Row(Guid Id, string Action, string? Before, string? After);
}
