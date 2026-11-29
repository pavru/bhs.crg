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

    private static AppDbContext OpenContext() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseNpgsql(new NpgsqlConnectionStringBuilder(TestDatabases.ConnectionString(Suffix)) { Pooling = false }
            .ConnectionString).Options);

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
