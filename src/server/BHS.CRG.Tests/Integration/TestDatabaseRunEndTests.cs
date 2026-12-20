using System.Diagnostics;
using Npgsql;

namespace BHS.CRG.Tests.Integration;

/// <summary>Настоящие дочерние testhost: без этого потеря assembly hook осталась бы зелёной.</summary>
[CollectionDefinition("Database lifecycle", DisableParallelization = true)]
public sealed class DatabaseLifecycleCollection;

[Collection("Database lifecycle")]
public sealed class TestDatabaseRunEndTests
{
    [Theory]
    [InlineData("pass", false)]
    [InlineData("fail", false)]
    [InlineData("keep", true)]
    public async Task Завершение_процесса_чистит_базы_в_том_числе_при_падении(string mode, bool kept)
    {
        var name = NewName();
        try
        {
            var code = await RunAsync(name, mode);
            Assert.Equal(mode == "fail", code != 0);
            Assert.Equal(kept, await ExistsAsync(name));
            Assert.Equal(kept, await ExistsAsync(name + "_leaf"));
        }
        finally { await DropAsync(name); }
    }

    [Fact]
    public async Task Убитый_testhost_убирается_следующим_завершившимся_прогоном()
    {
        var orphan = NewName();
        var next = NewName();
        var signal = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        using var child = Start(orphan, "wait", signal);
        try
        {
            await ReadyAsync(child, signal);
            Assert.True(await ExistsAsync(orphan));
            child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync();
            Assert.Equal(0, await RunAsync(next, "pass"));
            Assert.False(await ExistsAsync(orphan));
            Assert.False(await ExistsAsync(orphan + "_leaf"));
        }
        finally
        {
            if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); }
            await DropAsync(orphan);
            await DropAsync(next);
            File.Delete(signal);
        }
    }

    [Fact]
    public async Task Ошибка_сборки_баз_делает_весь_прогон_красным_без_обрыва_чужого_соединения()
    {
        var name = NewName();
        var next = NewName();
        var signal = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        using var child = Start(name, "wait", signal);
        try
        {
            await ReadyAsync(child, signal);
            await using (var busy = new NpgsqlConnection(Connection(name)))
            {
                await busy.OpenAsync();
                File.WriteAllText(signal + ".release", "continue");
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                await child.WaitForExitAsync(deadline.Token);
                Assert.NotEqual(0, child.ExitCode);
                await using var ping = new NpgsqlCommand("SELECT 1", busy);
                Assert.Equal(1, await ping.ExecuteScalarAsync());
            }
            Assert.Equal(0, await RunAsync(next, "pass"));
            Assert.False(await ExistsAsync(name));
        }
        finally
        {
            if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); }
            await DropAsync(name);
            await DropAsync(next);
            File.Delete(signal);
            File.Delete(signal + ".release");
        }
    }

    private static string NewName() => IntegrationTestFixture.TestDatabasePrefix + "lc_" + Guid.NewGuid().ToString("N")[..10];
    private static string Connection(string name) => new NpgsqlConnectionStringBuilder(IntegrationTestFixture.TestConnectionString)
    { Database = name, Pooling = false }.ConnectionString;

    private static Process Start(string name, string mode, string? signal = null)
    {
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("vstest");
        start.ArgumentList.Add(typeof(TestDatabaseRunEndTests).Assembly.Location);
        start.ArgumentList.Add("--TestCaseFilter:FullyQualifiedName~" + nameof(TestDatabaseLifecycleProbe));
        start.ArgumentList.Add("--logger:console;verbosity=minimal");
        start.Environment["BHS_TEST_DB"] = name;
        start.Environment["BHS_DB_LIFECYCLE_PROBE"] = mode;
        start.Environment.Remove("BHS_TEST_KEEP_DB");
        if (mode == "keep") start.Environment["BHS_TEST_KEEP_DB"] = "1";
        if (signal is not null) start.Environment["BHS_DB_LIFECYCLE_SIGNAL"] = signal;
        var child = Process.Start(start)!;
        child.OutputDataReceived += (_, _) => { };
        child.ErrorDataReceived += (_, _) => { };
        child.BeginOutputReadLine();
        child.BeginErrorReadLine();
        return child;
    }

    private static async Task<int> RunAsync(string name, string mode)
    {
        using var child = Start(name, mode);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            await child.WaitForExitAsync(timeout.Token);
            return child.ExitCode;
        }
        finally { if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); } }
    }

    private static async Task ReadyAsync(Process process, string path)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!File.Exists(path))
        {
            Assert.False(process.HasExited, "дочерний testhost завершился до подготовки баз");
            await Task.Delay(50, timeout.Token);
        }
    }

    private static async Task<bool> ExistsAsync(string name)
    {
        await using var connection = new NpgsqlConnection(Connection("postgres"));
        await connection.OpenAsync();
        await using var query = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM pg_database WHERE datname = @name)", connection);
        query.Parameters.AddWithValue("name", name);
        return (bool)(await query.ExecuteScalarAsync())!;
    }

    private static async Task DropAsync(string name)
    {
        await using var connection = new NpgsqlConnection(Connection("postgres"));
        await connection.OpenAsync();
        foreach (var target in new[] { name, name + "_leaf" })
        {
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS {TestDatabases.Quote(target)}", connection);
            await drop.ExecuteNonQueryAsync();
        }
    }
}

[Collection("Database lifecycle")]
public sealed class TestDatabaseLifecycleProbe
{
    private static NpgsqlDataSource? pooled;
    [Fact]
    public async Task Дочерний_прогон_создаёт_базы_и_предоставляет_уборку_assembly_runner()
    {
        var mode = Environment.GetEnvironmentVariable("BHS_DB_LIFECYCLE_PROBE");
        if (mode is null) return;
        await TestRunDatabase.ClaimAsync(IntegrationTestFixture.TestConnectionString, TimeSpan.Zero);
        pooled = BackendConnectionTrace.CreateDataSource(IntegrationTestFixture.TestConnectionString);
        await using (var idle = await pooled.OpenConnectionAsync())
        {
            await using var ping = new NpgsqlCommand("SELECT 1", idle);
            await ping.ExecuteScalarAsync();
        }
        var leaf = TestDatabases.Name("leaf");
        var adminString = new NpgsqlConnectionStringBuilder(IntegrationTestFixture.TestConnectionString)
        { Database = "postgres", Pooling = false }.ConnectionString;
        await using (var admin = new NpgsqlConnection(adminString))
        {
            await admin.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE {TestDatabases.Quote(leaf)}", admin);
            await create.ExecuteNonQueryAsync();
        }
        if (mode == "wait")
        {
            var signal = Environment.GetEnvironmentVariable("BHS_DB_LIFECYCLE_SIGNAL")!;
            File.WriteAllText(signal, "ready");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            while (!File.Exists(signal + ".release")) await Task.Delay(50, timeout.Token);
        }
        Assert.False(mode == "fail", "намеренно красный дочерний тест: базы всё равно должны удалиться");
    }
}
