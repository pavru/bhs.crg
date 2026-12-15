using System.Reflection;
using Npgsql;
using Xunit.Abstractions;
using Xunit.Sdk;

[assembly: TestFramework("BHS.CRG.Tests.Integration.DatabaseTestFramework", "BHS.CRG.Tests")]

namespace BHS.CRG.Tests.Integration;

/// <summary>Уборка после ВСЕХ коллекций, включая красный прогон и обычный dotnet test.</summary>
public sealed class DatabaseTestFramework(IMessageSink sink) : XunitTestFramework(sink)
{
    protected override ITestFrameworkExecutor CreateExecutor(AssemblyName assemblyName) =>
        new DatabaseExecutor(assemblyName, SourceInformationProvider, DiagnosticMessageSink);

    private sealed class DatabaseExecutor(AssemblyName assembly, ISourceInformationProvider source, IMessageSink sink)
        : XunitTestFrameworkExecutor(assembly, source, sink)
    {
        protected override async void RunTestCases(IEnumerable<IXunitTestCase> cases, IMessageSink execution,
            ITestFrameworkExecutionOptions options)
        {
            using var trace = BackendConnectionTrace.Start(execution);
            using var runner = new DatabaseRunner(TestAssembly, cases, DiagnosticMessageSink,
                trace is null ? execution : trace, options);
            await runner.RunAsync();
        }
    }

    private sealed class DatabaseRunner(ITestAssembly assembly, IEnumerable<IXunitTestCase> cases,
        IMessageSink diagnostics, IMessageSink execution, ITestFrameworkExecutionOptions options)
        : XunitTestAssemblyRunner(assembly, cases, diagnostics, execution, options)
    {
        private readonly BackendPoolTimeoutEvidence? _timeoutEvidence = BackendPoolTimeoutEvidence.Start();

        protected override async Task BeforeTestAssemblyFinishedAsync()
        {
            await base.BeforeTestAssemblyFinishedAsync();
            await Aggregator.RunAsync(async () =>
            {
                try
                {
                    await TestRunDatabase.ReleaseAllClaimsAsync();
                    NpgsqlConnection.ClearAllPools();
                    await TestDatabaseLifecycle.Registry.CleanupAsync();
                }
                finally
                {
                    try { TestDatabaseLifecycle.Registry.Dispose(); }
                    finally { _timeoutEvidence?.Dispose(); }
                }
            });
        }
    }
}

internal static class TestDatabaseLifecycle
{
    internal static readonly string ApplicationName = $"BHS.CRG tests, pid {Environment.ProcessId} {Guid.NewGuid():N}";
    internal static readonly TestDatabaseRegistry Registry = TestDatabaseRegistry.CreateDefault();
}
