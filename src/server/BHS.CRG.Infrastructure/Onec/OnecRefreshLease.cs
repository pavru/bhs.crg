using BHS.CRG.Domain.Common;
using BHS.CRG.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace BHS.CRG.Infrastructure.Onec;

/// <summary>Сессионный замок исполнения. После потери сессии его нельзя восстановить для уже начатой попытки.</summary>
internal sealed class OnecRefreshLease(NpgsqlConnection connection) : IAsyncDisposable
{
    private readonly int _ownerPid = connection.ProcessID;

    internal static async Task<OnecRefreshLease?> TryAcquireAsync(AppDbContext db, CancellationToken ct)
    {
        var options = new NpgsqlConnectionStringBuilder(db.Database.GetConnectionString())
        {
            Pooling = false,
            Multiplexing = false,
            Enlist = false,
            KeepAlive = 5,
        };
        var connection = new NpgsqlConnection(options.ConnectionString);
        try
        {
            await connection.OpenAsync(ct);
            // Если прокси оставил на сервере сокет упавшего процесса, сессия всё равно освободит замок.
            await using var expiry = new NpgsqlCommand("SET idle_session_timeout = '30s'", connection);
            await expiry.ExecuteNonQueryAsync(ct);
            await using var command = new NpgsqlCommand("SELECT pg_try_advisory_lock(@key)", connection);
            command.Parameters.AddWithValue("key", AdvisoryLockKeys.OnecNomenclatureRefresh);
            if (await command.ExecuteScalarAsync(ct) is true)
            {
                db.Database.SetDbConnection(connection);
                return new OnecRefreshLease(connection);
            }
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }

        await connection.DisposeAsync();
        return null;
    }

    internal async Task<IDbContextTransaction> BeginTransactionAsync(AppDbContext db, CancellationToken ct)
    {
        var transaction = await db.Database.BeginTransactionAsync(ct);
        if (connection.ProcessID == _ownerPid) return transaction;
        await transaction.DisposeAsync();
        throw new InvalidOperationException("Сеанс выполнения обновления номенклатуры 1С больше не принадлежит попытке.");
    }

    internal async Task VerifyAsync(CancellationToken ct)
    {
        // NpgsqlCommand не открывает новое соединение. Сессия без замка не может стать владельцем попытки.
        if (connection.ProcessID != _ownerPid)
            throw new InvalidOperationException("Сеанс выполнения обновления номенклатуры 1С больше не принадлежит попытке.");
        await using var command = new NpgsqlCommand("SELECT 1", connection) { CommandTimeout = 5 };
        await command.ExecuteScalarAsync(ct);
    }

    internal async Task<T> WhileHeldAsync<T>(Func<CancellationToken, Task<T>> read, CancellationToken ct)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var cadence = new PeriodicTimer(TimeSpan.FromSeconds(3));
        var pending = read(lifetime.Token);
        try
        {
            while (!pending.IsCompleted)
            {
                var tick = cadence.WaitForNextTickAsync(lifetime.Token).AsTask();
                if (await Task.WhenAny(pending, tick) == pending) break;
                await tick;
                await VerifyAsync(lifetime.Token);
            }

            return await pending;
        }
        finally
        {
            if (!pending.IsCompleted)
            {
                await lifetime.CancelAsync();
                try { await pending; }
                catch (Exception) when (lifetime.IsCancellationRequested)
                {
                    // Источник уже не может публиковать. Сохраняем исходную ошибку потери владения.
                }
            }
        }
    }

    public ValueTask DisposeAsync() => connection.DisposeAsync();
}
