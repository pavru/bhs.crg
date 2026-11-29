using BHS.CRG.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace BHS.CRG.Tests.Integration;

public sealed class InstanceIdentityMigrationTests : IAsyncLifetime
{
    private const string Suffix = "instance_migration";
    private static readonly string Name = TestDatabases.Name(Suffix);

    public async Task InitializeAsync()
    {
        await DropAsync();
        await AdminAsync($"CREATE DATABASE {TestDatabases.Quote(Name)}");
    }

    public Task DisposeAsync() => Environment.GetEnvironmentVariable("BHS_TEST_KEEP_DB") is { Length: > 0 }
        ? Task.CompletedTask : DropAsync();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Two_connections_initialize_one_instance_on_fresh_and_previous_schemas(bool upgrade)
    {
        await using var first = OpenContext();
        await using var second = OpenContext();
        if (upgrade)
        {
            var previous = first.Database.GetMigrations().Reverse()
                .SkipWhile(migration => !migration.EndsWith("_InstanceIdentity", StringComparison.Ordinal)).Skip(1).First();
            await first.GetService<IMigrator>().MigrateAsync(previous);
        }

        await first.Database.MigrateAsync();
        var store1 = new InstanceIdentityStore(first, null!);
        var store2 = new InstanceIdentityStore(second, null!);
        await Task.WhenAll(store1.InitializeAsync(), store2.InitializeAsync());
        var state = await store1.ReadAsync(default);
        Assert.NotEqual(Guid.Empty, state.InstanceId);
        Assert.Equal(1, state.Version);
        Assert.Equal(state, await store2.ReadAsync(default));

        await using var restarted = OpenContext();
        var store3 = new InstanceIdentityStore(restarted, null!);
        await store3.InitializeAsync();
        Assert.Equal(state, await store3.ReadAsync(default));
    }

    [Fact]
    public async Task Startup_lock_serializes_one_database_and_releases_after_an_error()
    {
        const string otherSuffix = "instance_start_other";
        var other = TestDatabases.Name(otherSuffix);
        await AdminAsync($"DROP DATABASE IF EXISTS {TestDatabases.Quote(other)} WITH (FORCE)");
        await AdminAsync($"CREATE DATABASE {TestDatabases.Quote(other)}");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var first = OpenContext();
            await using var second = OpenContext();
            await using var independent = OpenContext(otherSuffix);
            Task<NpgsqlConnection>? waiting = null;
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                await using var held = await DatabaseStartupLock.AcquireAsync(first, timeout.Token);
                Assert.False(new NpgsqlConnectionStringBuilder(held.ConnectionString).Pooling);
                waiting = DatabaseStartupLock.AcquireAsync(second, timeout.Token);
                await using var separate = await DatabaseStartupLock.AcquireAsync(independent, timeout.Token);
                Assert.False(waiting.IsCompleted);
                await DatabaseStartupLock.VerifyAsync(separate, timeout.Token);
                throw new InvalidOperationException("Ошибка держателя");
            });

            await using var next = await waiting!;
            await DatabaseStartupLock.VerifyAsync(next, timeout.Token);
        }
        finally
        {
            await AdminAsync($"DROP DATABASE {TestDatabases.Quote(other)} WITH (FORCE)");
        }
    }

    [Fact]
    public async Task Lost_startup_session_blocks_later_writes_and_rollback_drains_the_successor()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        await using var bootstrap = OpenContext();
        await bootstrap.Database.ExecuteSqlRawAsync("CREATE TABLE startup_probe (value integer NOT NULL)", ct);
        await using var holder = await DatabaseStartupLock.AcquireAsync(bootstrap, ct);
        using var fence = StartupDatabaseWrites.Enter(holder);
        await using var stale = OpenContext();
        await using (var tx = await stale.Database.BeginTransactionAsync(ct))
        {
            await stale.Database.ExecuteSqlRawAsync("INSERT INTO startup_probe VALUES (1)", ct);
            await bootstrap.Database.ExecuteSqlAsync($"SELECT pg_terminate_backend({holder.ProcessID})", ct);
            var successor = DatabaseStartupLock.AcquireAsync(bootstrap, ct);
            var stopped = await Assert.ThrowsAsync<InvalidOperationException>(
                () => stale.Database.ExecuteSqlRawAsync("INSERT INTO startup_probe VALUES (2)", ct));
            Assert.Contains("Потеряна блокировка", stopped.Message);
            await Assert.ThrowsAsync<InvalidOperationException>(() => tx.CommitAsync(ct));
            Assert.False(successor.IsCompleted);
            await tx.RollbackAsync(ct);

            await using var next = await successor;
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => stale.Database.ExecuteSqlRawAsync("INSERT INTO startup_probe VALUES (3)", ct));
            using var active = StartupDatabaseWrites.Enter(next);
            await using var actual = OpenContext();
            await actual.Database.ExecuteSqlRawAsync("INSERT INTO startup_probe VALUES (4)", ct);
        }
        Assert.Equal([4], await bootstrap.Database.SqlQueryRaw<int>("SELECT value AS \"Value\" FROM startup_probe").ToListAsync(ct));
    }

    private static AppDbContext OpenContext(string suffix = Suffix)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(
            new NpgsqlConnectionStringBuilder(TestDatabases.ConnectionString(suffix)) { Pooling = false }.ConnectionString);
        StartupDatabaseWrites.Configure(options);
        return new(options.Options);
    }

    private static Task DropAsync() => AdminAsync($"DROP DATABASE IF EXISTS {TestDatabases.Quote(Name)} WITH (FORCE)");

    private static async Task AdminAsync(string sql)
    {
        var options = new NpgsqlConnectionStringBuilder(IntegrationTestFixture.TestConnectionString) { Database = "postgres" };
        await using var db = new NpgsqlConnection(options.ConnectionString);
        await db.OpenAsync();
        await using var command = new NpgsqlCommand(sql, db);
        await command.ExecuteNonQueryAsync();
    }
}
