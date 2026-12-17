using System.Diagnostics.Metrics;
using System.Text.Json;

namespace BHS.CRG.Tests.Integration;

/// <summary>Счётчик ожидания пула Npgsql без трассировки запросов и строк подключения.</summary>
internal sealed class BackendPoolTimeoutEvidence : IDisposable
{
    private readonly string _directory;
    private readonly MeterListener _listener = new();
    private readonly string _events;
    private readonly object _sync = new();
    private int _instrumentSeen;
    private int _timeouts;

    private BackendPoolTimeoutEvidence(string directory)
    {
        _directory = directory;
        _events = Path.Combine(_directory, $"pool-timeout-events-{Environment.ProcessId}.txt");
        _listener.SetMeasurementEventCallback<int>((_, count, _, _) =>
        {
            Interlocked.Add(ref _timeouts, count);
            lock (_sync)
                File.AppendAllText(_events, FormattableString.Invariant($"{count}\n"));
        });
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == "Npgsql" &&
                instrument is Counter<int> { Name: "db.client.connection.npgsql.timeouts" })
            {
                listener.EnableMeasurementEvents(instrument);
                Volatile.Write(ref _instrumentSeen, 1);
                lock (_sync)
                    File.AppendAllText(_events, "ready\n");
            }
        };
        _listener.Start();
    }

    internal static BackendPoolTimeoutEvidence? Start()
    {
        var directory = Environment.GetEnvironmentVariable("BHS_BACKEND_STREAM_DIR");
        return string.IsNullOrEmpty(directory) ? null : new BackendPoolTimeoutEvidence(directory);
    }

    public void Dispose()
    {
        _listener.Dispose();
        File.WriteAllText(Path.Combine(_directory, $"pool-timeouts-{Environment.ProcessId}.json"),
            JsonSerializer.Serialize(new
            {
                processId = Environment.ProcessId,
                instrumentSeen = Volatile.Read(ref _instrumentSeen) != 0,
                poolTimeouts = Volatile.Read(ref _timeouts),
            }));
    }
}
