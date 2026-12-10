using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;

namespace BHS.CRG.Tests.Integration;

/// <summary>Точный список баз процесса; паролей в журнале нет. Общий каталог связывает worktree.</summary>
internal sealed class TestDatabaseRegistry(string directory, int processId, long started, bool keep, string? applicationName = null) : IDisposable
{
    private readonly string run = Guid.NewGuid().ToString("N");
    private readonly object sync = new();
    private readonly Dictionary<string, (string Connection, HashSet<string> Names, FileStream Lease)> endpoints = new();
    private bool disposed;
    internal sealed record Manifest(int ProcessId, long Started, bool Keep, string[] Names, string? ApplicationName = null);

    internal static TestDatabaseRegistry CreateDefault() => new(
        Path.Combine(Path.GetTempPath(), "bhs-crg-test-databases"), Environment.ProcessId,
        Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks,
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("BHS_TEST_KEEP_DB")), TestDatabaseLifecycle.ApplicationName);

    internal void Track(string connectionString)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        TestRunDatabase.EnsureTestName(connectionString);
        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        var endpoint = Endpoint(builder);
        lock (sync)
        {
            if (endpoints.TryGetValue(endpoint, out var saved) && saved.Names.Contains(builder.Database!)) return;
            using var gate = Lock(endpoint);
            if (!endpoints.ContainsKey(endpoint))
                endpoints.Add(endpoint, (connectionString, new(StringComparer.Ordinal),
                    new FileStream(ManifestPath(endpoint) + ".lease", FileMode.OpenOrCreate,
                        FileAccess.ReadWrite, FileShare.None)));
            var names = endpoints[endpoint].Names;
            names.Add(builder.Database!);
            try
            {
                var path = ManifestPath(endpoint);
                var temp = path + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(new Manifest(processId, started, keep, names.ToArray(), applicationName)));
                File.Move(temp, path, overwrite: true);
            }
            catch
            {
                names.Remove(builder.Database!);
                throw;
            }
        }
    }

    // Здесь и при записи берётся один межпроцессный замок: новый прогон не зарегистрирует
    // намерение создать базу между проверкой владельцев и DROP. Сам CREATE идёт после Track.
    internal async Task CleanupAsync()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var failures = new List<Exception>();
        foreach (var (endpoint, saved) in endpoints.ToArray())
        {
            using var gate = Lock(endpoint);
            var manifests = ReadManifests(endpoint);
            var ours = ManifestPath(endpoint);
            // Своим точным списком располагаем и в памяти: удалённый извне журнал не отменяет уборку.
            manifests.RemoveAll(m => m.Path == ours);
            manifests.Add((ours, new Manifest(processId, started, keep, saved.Names.ToArray(), applicationName)));
            var liveNames = manifests.Where(m => m.Path != ours && OwnerAlive(m))
                .SelectMany(m => m.Value.Names).ToHashSet(StringComparer.Ordinal);
            var keptNames = manifests.Where(m => m.Value.Keep).SelectMany(m => m.Value.Names)
                .ToHashSet(StringComparer.Ordinal);
            if (!keep) keptNames.ExceptWith(saved.Names); // явное повторное использование имени этим прогоном
            liveNames.UnionWith(keptNames);
            // Свой прогон первым закрывает свои пулы: старый журнал того же имени не должен
            // пытаться удалить базу, пока её держат соединения текущего владельца.
            var removable = manifests.Where(m => !m.Value.Keep && (m.Path == ours || !OwnerAlive(m)))
                .OrderBy(m => m.Path == ours ? 0 : 1).ToArray();
            if (removable.Length == 0) continue;
            var admin = new NpgsqlConnectionStringBuilder(saved.Connection)
            {
                Database = "postgres", Pooling = false,
                ApplicationName = "BHS.CRG test database cleanup", Timeout = 10, CommandTimeout = 10,
            };
            await using var connection = new NpgsqlConnection(admin.ConnectionString);
            try
            {
                await connection.OpenAsync();
                foreach (var entry in removable)
                {
                    var complete = true;
                    foreach (var name in entry.Value.Names)
                    {
                        if (liveNames.Contains(name)) { complete = false; continue; }
                        try { await DropIdleAsync(connection, name, entry.Value); }
                        catch (Exception error)
                        {
                            complete = false;
                            failures.Add(new InvalidOperationException($"Не удалена тестовая база «{name}»: {error.Message}", error));
                        }
                    }
                    if (complete)
                    {
                        File.Delete(entry.Path);
                        if (entry.Path == ours) saved.Lease.Dispose();
                        File.Delete(entry.Path + ".lease");
                    }
                }
            }
            catch (Exception error) { failures.Add(error); }
        }
        if (failures.Count != 0) throw new AggregateException("Не завершена очистка тестовых баз; журнал оставлен для повтора.", failures);
    }

    private static async Task DropIdleAsync(NpgsqlConnection connection, string name, Manifest owner)
    {
        // Никакого LIKE и FORCE: даже испорченный журнал не даёт удалить рабочую/служебную базу
        // или оборвать подключение соседнего теста. Имена проверяются независимо при чтении журнала.
        TestRunDatabase.EnsureTestName(new NpgsqlConnectionStringBuilder { Database = name }.ConnectionString);
        // EF Core создаёт отдельные NpgsqlDataSource: ClearAllPools их не охватывает.
        // Закрываем только соединения завершённого владельца по случайной метке прогона.
        var prefix = $"BHS.CRG tests, pid {owner.ProcessId} ";
        if (owner.ApplicationName is { } tag && tag.StartsWith(prefix, StringComparison.Ordinal)
            && Guid.TryParseExact(tag[prefix.Length..], "N", out _))
        {
            await using var close = new NpgsqlCommand(
                "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = @name "
                + "AND application_name = @owner AND pid <> pg_backend_pid() AND backend_type = 'client backend'", connection);
            close.Parameters.AddWithValue("name", name);
            close.Parameters.AddWithValue("owner", tag);
            await close.ExecuteNonQueryAsync();
        }
        await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS {TestDatabases.Quote(name)}", connection);
        await drop.ExecuteNonQueryAsync();
    }

    private List<(string Path, Manifest Value)> ReadManifests(string endpoint)
    {
        var result = new List<(string, Manifest)>();
        foreach (var path in Directory.EnumerateFiles(directory, endpoint + "-*.json"))
        {
            var manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(path))
                ?? throw new InvalidDataException($"Пустой журнал тестовых баз: {path}");
            foreach (var name in manifest.Names)
                TestRunDatabase.EnsureTestName(new NpgsqlConnectionStringBuilder { Database = name }.ConnectionString);
            result.Add((path, manifest));
        }
        return result;
    }

    private FileStream Lock(string endpoint)
    {
        Directory.CreateDirectory(directory);
        var deadline = Stopwatch.StartNew();
        while (true)
        {
            try { return new FileStream(Path.Combine(directory, endpoint + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (deadline.Elapsed < TimeSpan.FromSeconds(30)) { Thread.Sleep(25); }
        }
    }

    private string ManifestPath(string endpoint) => Path.Combine(directory, $"{endpoint}-{processId}-{run}.json");

    private static string Endpoint(NpgsqlConnectionStringBuilder builder) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes($"{builder.Host?.ToLowerInvariant()}:{builder.Port}/{builder.Username}")))[..24];

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        foreach (var saved in endpoints.Values) saved.Lease.Dispose();
    }

    private static bool OwnerAlive((string Path, Manifest Value) entry)
    {
        // Время старта Process на Linux вычисляется с погрешностью. Аренда не зависит от
        // часов и PID: FileShare.None удерживается весь прогон и снимается ОС при его гибели.
        try
        {
            using var lease = new FileStream(entry.Path + ".lease", FileMode.Open,
                FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (FileNotFoundException) { }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return true; }

        // Старый журнал без аренды: сохраняем любой существующий PID. Ошибка в сторону
        // сохранения безопаснее удаления базы живого старого прогона.
        try
        {
            using var process = Process.GetProcessById(entry.Value.ProcessId);
            return !process.HasExited;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return true; }
    }
}
