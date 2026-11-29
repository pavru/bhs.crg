using System.Data.Common;
using BHS.CRG.Domain.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;

namespace BHS.CRG.Infrastructure.Persistence;

public sealed class StartupDatabaseOptions<TContext> : IDbContextOptionsConfiguration<TContext>
    where TContext : DbContext
{
    public void Configure(IServiceProvider services, DbContextOptionsBuilder options) =>
        StartupDatabaseWrites.Configure(options);
}

public sealed class StartupDatabaseWrites : IDisposable
{
    private static readonly AsyncLocal<StartupDatabaseWrites?> Active = new();
    private readonly StartupDatabaseWrites? _previous;
    private readonly int _holderPid;
    private readonly string _holderName;

    private StartupDatabaseWrites(NpgsqlConnection holder)
    {
        _holderPid = holder.ProcessID;
        _holderName = new NpgsqlConnectionStringBuilder(holder.ConnectionString).ApplicationName!;
        _previous = Active.Value;
        Active.Value = this;
    }

    public static StartupDatabaseWrites Enter(NpgsqlConnection holder) => new(holder);

    public void Dispose() => Active.Value = _previous;

    public static void Configure(DbContextOptionsBuilder options)
    {
        if (Active.Value is not { } guard) return;
        var current = options.Options.Extensions.OfType<RelationalOptionsExtension>().Single();
        var connection = new NpgsqlConnectionStringBuilder(current.ConnectionString)
        {
            Pooling = false,
            Multiplexing = false,
        };
        options.UseNpgsql(connection.ConnectionString)
            .AddInterceptors(new Commands(guard), new Commits(guard));
    }

    // Разделяемый барьер живёт на физическом рабочем соединении до его закрытия.
    // Сначала барьер, затем проверка владельца: проверенная команда не может пересечься с новым стартом.
    private const string Check = """
        SELECT CASE WHEN EXISTS (
            SELECT 1 FROM pg_locks
            WHERE locktype = 'advisory' AND pid = pg_backend_pid() AND granted AND mode = 'ShareLock'
              AND classid = (@barrier >> 32)::oid AND objid = (@barrier & 4294967295)::oid AND objsubid = 1
        ) THEN true ELSE pg_try_advisory_lock_shared(@barrier) END
        """;

    private const string CheckOwner = """
        SELECT EXISTS (
            SELECT 1 FROM pg_locks l JOIN pg_stat_activity a USING (pid)
            WHERE l.locktype = 'advisory' AND l.pid = @pid AND l.granted AND l.mode = 'ExclusiveLock'
              AND l.classid = (@leader >> 32)::oid AND l.objid = (@leader & 4294967295)::oid AND l.objsubid = 1
              AND l.database = (SELECT oid FROM pg_database WHERE datname = current_database())
              AND a.application_name = @holder
        )
        """;

    private void Require(DbConnection connection, DbTransaction? transaction)
    {
        using var barrier = Barrier(connection, transaction);
        if (barrier.ExecuteScalar() is not true) throw Lost();
        using var owner = Owner(connection, transaction);
        if (owner.ExecuteScalar() is not true) throw Lost();
    }

    private async ValueTask RequireAsync(DbConnection connection, DbTransaction? transaction, CancellationToken ct)
    {
        await using var barrier = Barrier(connection, transaction);
        if (await barrier.ExecuteScalarAsync(ct) is not true) throw Lost();
        await using var owner = Owner(connection, transaction);
        if (await owner.ExecuteScalarAsync(ct) is not true) throw Lost();
    }

    private static NpgsqlCommand Barrier(DbConnection connection, DbTransaction? transaction)
    {
        var probe = new NpgsqlCommand(Check, (NpgsqlConnection)connection, (NpgsqlTransaction?)transaction);
        probe.Parameters.AddWithValue("barrier", AdvisoryLockKeys.DatabaseStartupWrites);
        return probe;
    }

    private NpgsqlCommand Owner(DbConnection connection, DbTransaction? transaction)
    {
        var probe = new NpgsqlCommand(CheckOwner, (NpgsqlConnection)connection, (NpgsqlTransaction?)transaction);
        probe.Parameters.AddWithValue("leader", AdvisoryLockKeys.DatabaseStartup);
        probe.Parameters.AddWithValue("pid", _holderPid);
        probe.Parameters.AddWithValue("holder", _holderName);
        return probe;
    }

    private static InvalidOperationException Lost() => new("Потеряна блокировка запуска PostgreSQL.");

    private sealed class Commands(StartupDatabaseWrites guard) : DbCommandInterceptor
    {
        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result) => Check(command, result);
        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result) => Check(command, result);
        public override InterceptionResult<object> ScalarExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result) => Check(command, result);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken ct)
            => CheckAsync(command, result, ct);
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken ct)
            => CheckAsync(command, result, ct);
        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken ct)
            => CheckAsync(command, result, ct);

        private InterceptionResult<T> Check<T>(DbCommand command, InterceptionResult<T> result)
        {
            guard.Require(command.Connection!, command.Transaction);
            return result;
        }

        private async ValueTask<InterceptionResult<T>> CheckAsync<T>(
            DbCommand command, InterceptionResult<T> result, CancellationToken ct)
        {
            await guard.RequireAsync(command.Connection!, command.Transaction, ct);
            return result;
        }
    }

    private sealed class Commits(StartupDatabaseWrites guard) : DbTransactionInterceptor
    {
        public override InterceptionResult TransactionCommitting(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result)
        {
            guard.Require(transaction.Connection!, transaction);
            return result;
        }

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken ct)
        {
            await guard.RequireAsync(transaction.Connection!, transaction, ct);
            return result;
        }
    }
}
