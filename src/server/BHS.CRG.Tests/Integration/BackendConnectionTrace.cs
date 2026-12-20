using System.Diagnostics;
using System.Data;
using System.Diagnostics.Metrics;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit.Abstractions;

namespace BHS.CRG.Tests.Integration;

internal sealed class BackendConnectionTrace : Xunit.LongLivedMarshalByRefObject, ILoggerFactory, ILogger, IMessageSink
{
    private static BackendConnectionTrace? _current;
    private readonly IMessageSink _execution;
    private readonly StreamWriter _output;
    private readonly Dictionary<string, int> _poolLabels = new(StringComparer.Ordinal);
    private readonly MeterListener _meter = new();
    private readonly AsyncLocal<PendingRequest?> _pending = new();
    private readonly AsyncLocal<PhysicalAttempt?> _physicalAttempt = new();
    private readonly Timer _poolSamples;
    private readonly object _sync = new();
    private bool _disposed;
    private long _nextAttempt;
    private int _nextSource;
    private long _nextHost;

    private BackendConnectionTrace(string directory, IMessageSink execution)
    {
        _execution = execution;
        _output = new StreamWriter(Path.Combine(directory, $"connections-{Environment.ProcessId}.jsonl"));
        NpgsqlLoggingConfiguration.InitializeLogging(this);
        _meter.SetMeasurementEventCallback<int>(ObservePoolMetric);
        _meter.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == "Npgsql" &&
                instrument.Name is "db.client.connection.npgsql.pending_requests" or "db.client.connection.npgsql.timeouts"
                    or "db.client.connection.count" or "db.client.connection.max")
                listener.EnableMeasurementEvents(instrument);
        };
        _meter.Start();
        AppDomain.CurrentDomain.FirstChanceException += ObserveException;
        _current = this;
        Write("trace-start", new { TestDatabaseLifecycle.ApplicationName });
        _poolSamples = new Timer(_ => SamplePools(), null,
            TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    internal static BackendConnectionTrace? Start(IMessageSink execution)
    {
        var directory = Environment.GetEnvironmentVariable("BHS_BACKEND_STREAM_DIR");
        return Environment.GetEnvironmentVariable("BHS_BACKEND_POSTGRES_PROFILE") == "1"
            && !string.IsNullOrEmpty(directory) ? new BackendConnectionTrace(directory, execution) : null;
    }

    internal static void Claim(string action, NpgsqlConnection connection) =>
        _current?.Write(action, new
        {
            database = connection.Database,
            backendPid = connection.State == ConnectionState.Open ? (int?)connection.ProcessID : null,
        });

    internal static NpgsqlDataSource CreateDataSource(string connectionString)
    {
        if (_current is not { } trace)
            return NpgsqlDataSource.Create(connectionString);
        var name = $"test-source-{Interlocked.Increment(ref trace._nextSource)}";
        var builder = new NpgsqlDataSourceBuilder(connectionString) { Name = name };
        builder.UseLoggerFactory(new SourceLogger(trace, name));
        return builder.Build();
    }

    private sealed class SourceLogger(BackendConnectionTrace trace, string name) : ILoggerFactory, ILogger
    {
        public ILogger CreateLogger(string categoryName) => categoryName == "Npgsql.Connection" ? this : NullLogger.Instance;
        public void AddProvider(ILoggerProvider provider) => throw new NotSupportedException();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;
        public void Dispose() { }
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => trace.RecordConnection(eventId, state, name);
    }

    internal static HostLifecycle? StartHost(Type fixtureType, string connectionString)
    {
        if (_current is not { } trace)
            return null;
        var lifecycle = new HostLifecycle(trace, new
        {
            type = fixtureType.FullName,
            instance = Interlocked.Increment(ref trace._nextHost),
            database = new NpgsqlConnectionStringBuilder(connectionString).Database,
        });
        lifecycle.Record("host-start");
        return lifecycle;
    }

    internal sealed class HostLifecycle(BackendConnectionTrace trace, object data)
    {
        internal void Record(string action) => trace.Write(action, data);
    }

    private void ObserveException(object? sender, FirstChanceExceptionEventArgs args)
    {
        if (args.Exception is PostgresException { SqlState: "53300" } exception)
            Write("postgres-open-rejected", new { sqlState = exception.SqlState, attempt = _physicalAttempt.Value });
    }

    private sealed record PhysicalAttempt(long Id, object? Database, object? Configuration);

    private sealed class PendingRequest(long start)
    {
        internal readonly long Start = start;
        internal long PhysicalStart;
        internal long PhysicalTicks;
    }

    private void ObservePoolMetric(Instrument instrument, int value,
        ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state)
    {
        int? configuration = null;
        string? connectionState = null;
        foreach (var tag in tags)
        {
            if (tag.Key == "db.client.connection.pool.name" && tag.Value is string label)
                configuration = ConfigurationId(label);
            if (tag.Key == "db.client.connection.state")
                connectionState = tag.Value as string;
        }

        if (instrument.IsObservable)
        {
            Write("pool-sample", new { configuration, instrument = instrument.Name, connectionState, value });
            return;
        }

        if (instrument.Name == "db.client.connection.npgsql.timeouts")
        {
            Write("pool-timeout", new { configuration, value });
            return;
        }

        var now = Stopwatch.GetTimestamp();
        if (value > 0)
        {
            _pending.Value = new PendingRequest(now);
            Write("pool-pending-start", new { configuration, value });
        }
        else
        {
            var pending = _pending.Value;
            _pending.Value = null;
            var waitMilliseconds = pending is { PhysicalStart: 0 }
                ? (now - pending.Start - pending.PhysicalTicks) * 1000d / Stopwatch.Frequency
                : (double?)null;
            Write("pool-pending-end", new { configuration, value, waitMilliseconds });
        }
    }

    private int ConfigurationId(string label)
    {
        lock (_sync)
        {
            if (!_poolLabels.TryGetValue(label, out var id))
                _poolLabels.Add(label, id = _poolLabels.Count + 1);
            return id;
        }
    }

    public bool OnMessage(IMessageSinkMessage message)
    {
        switch (message)
        {
            case ITestCollectionStarting current: Write("collection-start", current.TestCollection.DisplayName); break;
            case ITestCollectionFinished current: Write("collection-end", current.TestCollection.DisplayName); break;
            case ITestClassStarting current: Write("class-start", current.TestClass.Class.Name); break;
            case ITestClassFinished current: Write("class-end", current.TestClass.Class.Name); break;
            case ITestStarting current: Write("test-start", TestIdentity(current.Test)); break;
            case ITestFinished current: Write("test-end", TestIdentity(current.Test)); break;
        }
        return _execution.OnMessage(message);
    }

    private static object TestIdentity(ITest test) => new
    {
        @class = test.TestCase.TestMethod.TestClass.Class.Name,
        method = test.TestCase.TestMethod.Method.Name,
        id = test.TestCase.UniqueID,
    };

    public ILogger CreateLogger(string categoryName) => categoryName == "Npgsql.Connection" ? this : NullLogger.Instance;
    public void AddProvider(ILoggerProvider provider) => throw new NotSupportedException();
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) => RecordConnection(eventId, state, null);

    private void RecordConnection<TState>(EventId eventId, TState state, string? sourceName)
    {
        var action = eventId.Id switch
        {
            NpgsqlEventId.OpeningConnection => "rent-start",
            NpgsqlEventId.OpenedConnection => "rent-end",
            NpgsqlEventId.ClosedConnection => "logical-close",
            NpgsqlEventId.OpeningPhysicalConnection => "physical-start",
            NpgsqlEventId.OpenedPhysicalConnection => "physical-open",
            NpgsqlEventId.ClosedPhysicalConnection => "physical-close",
            _ => null,
        };
        if (action is null || state is not IReadOnlyList<KeyValuePair<string, object?>> fields)
            return;

        if (_pending.Value is { } pending)
        {
            if (eventId.Id == NpgsqlEventId.OpeningPhysicalConnection)
                pending.PhysicalStart = Stopwatch.GetTimestamp();
            if (eventId.Id == NpgsqlEventId.OpenedPhysicalConnection && pending.PhysicalStart != 0)
            {
                pending.PhysicalTicks += Stopwatch.GetTimestamp() - pending.PhysicalStart;
                pending.PhysicalStart = 0;
            }
        }

        var data = new Dictionary<string, object?>();
        foreach (var field in fields)
        {
            if (field.Key is "Host" or "Port" or "Database" or "ConnectorId" or "DurationMs")
                data[field.Key] = field.Value;
            // Npgsql передаёт исходную строку в состоянии логгера. Она остаётся только в памяти.
            if (field.Key == "ConnectionString" && field.Value is string label)
                data["connectionConfiguration"] = ConfigurationId(sourceName ?? label);
        }
        if (eventId.Id == NpgsqlEventId.OpeningPhysicalConnection)
            _physicalAttempt.Value = new PhysicalAttempt(Interlocked.Increment(ref _nextAttempt),
                data.GetValueOrDefault("Database"), data.GetValueOrDefault("connectionConfiguration"));
        if (_physicalAttempt.Value is { } attempt &&
            eventId.Id is NpgsqlEventId.OpeningPhysicalConnection or NpgsqlEventId.OpenedPhysicalConnection)
        {
            data["attemptId"] = attempt.Id;
            if (eventId.Id == NpgsqlEventId.OpenedPhysicalConnection)
                _physicalAttempt.Value = null;
        }
        Write(action, data);
    }

    private void Write(string action, object data)
    {
        lock (_sync)
        {
            if (!_disposed)
                _output.WriteLine(JsonSerializer.Serialize(new
                {
                    utc = DateTimeOffset.UtcNow,
                    timestamp = Stopwatch.GetTimestamp(),
                    thread = Environment.CurrentManagedThreadId,
                    action,
                    data,
                }));
        }
    }

    private void SamplePools()
    {
        _meter.RecordObservableInstruments();
        lock (_sync)
        {
            if (!_disposed)
                _output.Flush();
        }
    }

    public void Dispose()
    {
        AppDomain.CurrentDomain.FirstChanceException -= ObserveException;
        _poolSamples.Dispose();
        _meter.Dispose();
        _current = null;
        lock (_sync)
        {
            Write("trace-end", new { });
            _disposed = true;
            _output.Dispose();
        }
    }
}
