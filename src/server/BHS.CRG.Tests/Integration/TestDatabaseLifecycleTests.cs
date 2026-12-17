using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace BHS.CRG.Tests.Integration;

[Collection("Database lifecycle")]
public sealed class TestDatabaseLifecycleTests : IAsyncLifetime
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "crg-db-cleanup-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> names = [];
    private readonly List<TestDatabaseRegistry> registries = [];
    private static string Connection(string name) => new NpgsqlConnectionStringBuilder(IntegrationTestFixture.TestConnectionString)
    {
        Database = name, Pooling = false,
    }.ConnectionString;

    private TestDatabaseRegistry Registry(bool keep = false, string? tag = null)
    {
        var registry = new TestDatabaseRegistry(directory, Environment.ProcessId,
            Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks, keep, tag);
        registries.Add(registry);
        return registry;
    }

    private void TrackEnded(string connection, bool keep = false)
    {
        var registry = Registry(keep);
        registry.Track(connection);
        registry.Dispose(); // процесс завершился: аренда снята, журнал остался
    }

    private async Task<string> CreateAsync()
    {
        var name = TestDatabases.Name("clean_" + Guid.NewGuid().ToString("N")[..10]);
        names.Add(name);
        await using var admin = new NpgsqlConnection(Connection("postgres"));
        await admin.OpenAsync();
        await using var command = new NpgsqlCommand($"CREATE DATABASE {TestDatabases.Quote(name)}", admin);
        await command.ExecuteNonQueryAsync();
        return name;
    }

    private static async Task<bool> ExistsAsync(string name)
    {
        await using var admin = new NpgsqlConnection(Connection("postgres"));
        await admin.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM pg_database WHERE datname = @name)", admin);
        command.Parameters.AddWithValue("name", name);
        return (bool)(await command.ExecuteScalarAsync())!;
    }

    [Fact]
    public async Task Пул_освобождается_после_остановки_последнего_хоста_базы()
    {
        var shared = new NpgsqlConnectionStringBuilder(Connection(await CreateAsync())) { Pooling = true };
        var other = new NpgsqlConnectionStringBuilder(Connection(await CreateAsync())) { Pooling = true };
        await using var claim = await TestRunDatabase.LockAsync(shared.ConnectionString, TimeSpan.Zero);
        await using var fixture = new IntegrationTestFixture();
        await using var first = Host(shared.ConnectionString);
        await using var second = Host(shared.ConnectionString);
        await using var neighbor = Host(other.ConnectionString);
        _ = first.Services;
        _ = second.Services;
        _ = neighbor.Services;

        var sharedPid = await BackendPidAsync(shared.ConnectionString);
        var neighborPid = await BackendPidAsync(other.ConnectionString);
        await first.DisposeAsync();
        Assert.Equal(sharedPid, await BackendPidAsync(shared.ConnectionString));
        await second.DisposeAsync();
        await using var sharedProbe = new NpgsqlConnection(Connection(shared.Database!));
        await sharedProbe.OpenAsync();
        await using var probe = new NpgsqlCommand("SELECT EXISTS (SELECT FROM pg_stat_activity WHERE pid = @pid)", sharedProbe);
        probe.Parameters.AddWithValue("pid", sharedPid);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (await probe.ExecuteScalarAsync(deadline.Token) is true)
            await Task.Delay(25, deadline.Token);
        Assert.Equal(neighborPid, await BackendPidAsync(other.ConnectionString));
        await using var ping = new NpgsqlCommand("SELECT 1", claim);
        Assert.Equal(1, await ping.ExecuteScalarAsync());

        Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> Host(string connectionString) =>
            fixture.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Postgres"] = connectionString,
                })));
    }

    private static async Task<int> BackendPidAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        return connection.ProcessID;
    }

    [Fact]
    public async Task Удаляет_только_зарегистрированные_базы_своего_прогона()
    {
        var owned = await CreateAsync();
        var unrelated = await CreateAsync();
        var registry = Registry();
        registry.Track(Connection(owned));
        await registry.CleanupAsync();
        Assert.False(await ExistsAsync(owned));
        Assert.True(await ExistsAsync(unrelated));
        Assert.Empty(Directory.GetFiles(directory, "*.json"));
    }

    [Fact]
    public async Task Удалённый_извне_журнал_не_теряет_свой_список_баз()
    {
        var name = await CreateAsync();
        var registry = Registry();
        registry.Track(Connection(name));
        File.Delete(Assert.Single(Directory.GetFiles(directory, "*.json")));
        await registry.CleanupAsync();
        Assert.False(await ExistsAsync(name));
    }

    [Fact]
    public async Task Следующий_прогон_убирает_остаток_оборванного_процесса()
    {
        var orphan = await CreateAsync();
        TrackEnded(Connection(orphan));
        var current = Registry();
        current.Track(Connection(await CreateAsync()));
        await current.CleanupAsync();
        Assert.False(await ExistsAsync(orphan));
        Assert.Empty(Directory.GetFiles(directory, "*.json"));
    }

    [Fact]
    public async Task Старый_журнал_того_же_имени_не_роняет_сбор_своего_отдельного_пула()
    {
        var name = await CreateAsync();
        TrackEnded(Connection(name));
        var tag = $"BHS.CRG tests, pid {Environment.ProcessId} {Guid.NewGuid():N}";
        var current = Registry(tag: tag);
        current.Track(Connection(name));
        await using var pool = BackendConnectionTrace.CreateDataSource(new NpgsqlConnectionStringBuilder(Connection(name))
        { Pooling = true, ApplicationName = tag }.ConnectionString);
        await using (var client = await pool.OpenConnectionAsync()) { }
        await current.CleanupAsync();
        Assert.False(await ExistsAsync(name));
        Assert.Empty(Directory.GetFiles(directory, "*.json"));
    }

    [Fact]
    public async Task Старый_журнал_не_удаляет_базу_сохранённую_текущим_прогоном()
    {
        var name = await CreateAsync();
        TrackEnded(Connection(name));
        var current = Registry(keep: true);
        current.Track(Connection(name));
        await current.CleanupAsync();
        Assert.True(await ExistsAsync(name));
        current.Dispose();
        var next = Registry();
        next.Track(Connection(await CreateAsync()));
        await next.CleanupAsync();
        Assert.True(await ExistsAsync(name));
    }

    [Fact]
    public async Task Живой_сосед_и_пересекающееся_имя_не_удаляются()
    {
        var shared = await CreateAsync();
        Registry().Track(Connection(shared));
        // В Linux StartTime двух процессов может различаться даже для одного PID.
        // Живая аренда должна защитить базу независимо от этих диагностических чисел.
        var path = Assert.Single(Directory.GetFiles(directory, "*.json"));
        var manifest = System.Text.Json.JsonSerializer.Deserialize<TestDatabaseRegistry.Manifest>(File.ReadAllText(path))!;
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(manifest with { ProcessId = int.MaxValue, Started = 0 }));
        var other = Registry();
        other.Track(Connection(shared));
        await other.CleanupAsync();
        Assert.True(await ExistsAsync(shared));
    }

    [Fact]
    public async Task Явно_сохранённая_база_не_собирается_следующим_прогоном()
    {
        var kept = await CreateAsync();
        TrackEnded(Connection(kept), keep: true);
        var current = Registry();
        current.Track(Connection(await CreateAsync()));
        await current.CleanupAsync();
        Assert.True(await ExistsAsync(kept));
    }

    [Fact]
    public async Task Занятое_соединение_не_обрывается_ошибка_видна_и_уборку_можно_повторить()
    {
        var name = await CreateAsync();
        var registry = Registry();
        registry.Track(Connection(name));
        await using (var busy = new NpgsqlConnection(Connection(name)))
        {
            await busy.OpenAsync();
            await Assert.ThrowsAsync<AggregateException>(() => registry.CleanupAsync());
            await using var ping = new NpgsqlCommand("SELECT 1", busy);
            Assert.Equal(1, await ping.ExecuteScalarAsync());
            Assert.NotEmpty(Directory.GetFiles(directory, "*.json"));
        }
        await registry.CleanupAsync();
        Assert.False(await ExistsAsync(name));
    }

    [Fact]
    public void Рабочее_и_служебное_имя_отвергаются_до_записи_журнала()
    {
        var registry = Registry();
        var working = IntegrationTestFixture.TestDatabasePrefix.TrimEnd('_');
        Assert.Throws<InvalidOperationException>(() => registry.Track(Connection(working)));
        Assert.Throws<InvalidOperationException>(() => registry.Track(Connection("postgres")));
        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    public void Журнал_не_содержит_пароль_строку_подключения_и_дубли_имён()
    {
        var registry = Registry();
        var name = TestDatabases.Name("clean_manifest");
        var builder = new NpgsqlConnectionStringBuilder(Connection(name)) { Password = "not-for-the-manifest" };
        registry.Track(builder.ConnectionString);
        registry.Track(builder.ConnectionString);
        var text = File.ReadAllText(Assert.Single(Directory.GetFiles(directory, "*.json")));
        Assert.DoesNotContain(builder.Password, text);
        Assert.DoesNotContain("Password", text);
        Assert.Equal(1, System.Text.Json.JsonDocument.Parse(text).RootElement.GetProperty("Names").GetArrayLength());
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var registry in registries) registry.Dispose();
        foreach (var name in names)
        {
            await using var admin = new NpgsqlConnection(Connection("postgres"));
            await admin.OpenAsync();
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS {TestDatabases.Quote(name)}", admin);
            await drop.ExecuteNonQueryAsync();
        }
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }
}
