using System.Collections.Concurrent;
using BHS.CRG.Api.Modules;
using BHS.CRG.Application.Documents;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace BHS.CRG.Tests.Integration;

[Collection("Integration")]
public sealed class ModuleTypeProjectorTests(IntegrationTestFixture fixture)
{
    [Fact]
    public async Task StartupReportsTheStoredUnitTargetWhenTheClassifierAlreadyHasItsFactoryName()
    {
        await fixture.ResetDatabaseAsync();
        var seed = new WorkTypeSeed(fixture);
        var (unit, work) = await seed.ClassifierAsync();
        await seed.SendAsync(new UpdateDocumentTypeCommand(unit.Id, unit.Name, "ПрежниеЕдиницы", unit.ParentId));
        var exact = await seed.TypeAsync(CoreRecordTypes.UnitCode, "Другие единицы");
        Assert.NotEqual(unit.Id, exact.Id);

        using var log = new ProjectionWarnings();
        await using var restarted = fixture.WithWebHostBuilder(builder => builder.ConfigureLogging(logging => logging.AddProvider(log)));
        _ = restarted.Services;

        var warning = Assert.Single(log.Messages, message => message.Contains($"Тип «{work.Code}»"));
        Assert.Contains($"сохранённой цели «{CoreRecordTypes.UnitCode}» ({unit.Id})", warning);
        Assert.DoesNotContain("занято", warning);
    }

    private sealed class ProjectionWarnings : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) =>
            categoryName == typeof(ModuleTypeProjector).FullName ? this : NullLogger.Instance;

        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Warning;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) Messages.Enqueue(formatter(state, exception));
        }

        public void Dispose() { }
    }
}
