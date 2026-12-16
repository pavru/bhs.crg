using Npgsql;

namespace BHS.CRG.Tests.Integration;

/// <summary>Пулы тестовой базы живут, пока ею пользуется хотя бы один хост процесса.</summary>
internal sealed class TestHostPostgresPools(string databaseKey) : IDisposable
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, DatabasePools> Running = new(StringComparer.Ordinal);
    private bool _released;

    internal static TestHostPostgresPools Register(string connectionString)
    {
        TestRunDatabase.EnsureTestName(connectionString);
        var key = TestRunDatabase.KeyOf(connectionString);
        lock (Gate)
        {
            if (!Running.TryGetValue(key, out var database))
                Running.Add(key, database = new DatabasePools());
            database.Hosts++;
            if (new NpgsqlConnectionStringBuilder(connectionString).Pooling)
                database.ConnectionStrings.Add(connectionString);
        }
        return new TestHostPostgresPools(key);
    }

    public void Dispose()
    {
        lock (Gate)
        {
            if (_released) return;
            _released = true;
            var database = Running[databaseKey];
            if (--database.Hosts != 0) return;

            Running.Remove(databaseKey);
            foreach (var connectionString in database.ConnectionStrings)
            {
                using var connection = new NpgsqlConnection(connectionString);
                NpgsqlConnection.ClearPool(connection);
            }
        }
    }

    private sealed class DatabasePools
    {
        internal int Hosts;
        internal readonly HashSet<string> ConnectionStrings = new(StringComparer.Ordinal);
    }
}
