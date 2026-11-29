using BHS.CRG.Domain.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace BHS.CRG.Infrastructure.Persistence;

public static class DatabaseStartupLock
{
    public static async Task<NpgsqlConnection> AcquireAsync(AppDbContext db, CancellationToken ct)
    {
        // Закрытие физического соединения освобождает сессионный замок даже при исключении.
        // EF и модули продолжают использовать свои соединения и свои транзакции.
        var options = new NpgsqlConnectionStringBuilder(db.Database.GetConnectionString())
        {
            Pooling = false,
            Multiplexing = false,
            Enlist = false,
            KeepAlive = 5,
            ApplicationName = $"BHS.CRG startup {Guid.NewGuid():N}",
        };
        var connection = new NpgsqlConnection(options.ConnectionString);
        try
        {
            try
            {
                await connection.OpenAsync(ct);
            }
            catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.InvalidCatalogName)
            {
                await CreateDatabaseAsync(db, ct);
                await connection.OpenAsync(ct);
            }

            // Порт Docker или TCP-прокси может не сразу передать серверу закрытие сокета процесса.
            // KeepAlive поддерживает живой сеанс, PostgreSQL закрывает исчезнувший сеанс сам.
            await using (var expiry = new NpgsqlCommand("SET idle_session_timeout = '15s'", connection))
                await expiry.ExecuteNonQueryAsync(ct);

            await using var command = new NpgsqlCommand("SELECT pg_advisory_lock(@key)", connection)
            {
                CommandTimeout = 0,
            };
            command.Parameters.AddWithValue("key", AdvisoryLockKeys.DatabaseStartup);
            await command.ExecuteNonQueryAsync(ct);

            // Если сеанс прежнего владельца уже исчез, его рабочие соединения ещё могут
            // завершать ранее отправленные команды. Дождаться их до первой команды нового старта.
            await using var drain = await connection.BeginTransactionAsync(ct);
            await using var barrier = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@key)", connection, drain)
            {
                CommandTimeout = 0,
            };
            barrier.Parameters.AddWithValue("key", AdvisoryLockKeys.DatabaseStartupWrites);
            await barrier.ExecuteNonQueryAsync(ct);
            await drain.CommitAsync(ct);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public static async Task VerifyAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var probe = new NpgsqlCommand("SELECT 1", connection);
        await probe.ExecuteScalarAsync(ct);
    }

    private static async Task CreateDatabaseAsync(AppDbContext db, CancellationToken ct)
    {
        try
        {
            await db.GetService<IRelationalDatabaseCreator>().CreateAsync(ct);
        }
        catch (PostgresException error) when (
            error.SqlState == PostgresErrorCodes.DuplicateDatabase ||
            error is { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "pg_database_datname_index" })
        {
            // Параллельный процесс создал саму базу. Оба всё равно берут замок в ней до миграций.
        }
    }
}
