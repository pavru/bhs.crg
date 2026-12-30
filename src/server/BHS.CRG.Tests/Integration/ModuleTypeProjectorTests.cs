using System.Collections.Concurrent;
using BHS.CRG.Api.Modules;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Documents;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace BHS.CRG.Tests.Integration;

[Collection("Integration")]
public sealed class ModuleTypeProjectorTests(IntegrationTestFixture fixture)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartupReportsWhyTheStoredUnitTargetBlocksProjection(bool targetExists)
    {
        await fixture.ResetDatabaseAsync();
        var seed = new WorkTypeSeed(fixture);
        var unit = await seed.TypeAsync(CoreRecordTypes.UnitCode, "Прежние единицы");
        var work = await seed.TypeAsync(CoreRecordTypes.WorkTypeCode, "Прежний классификатор", $$"""
            {"fields":[{"key":"ЕдиницаИзмерения","type":"complex","typeId":"{{unit.Id}}"}]}
            """);
        if (targetExists)
            await seed.SendAsync(new UpdateDocumentTypeCommand(unit.Id, unit.Name, "ПрежниеЕдиницы", unit.ParentId));
        else
        {
            using var scope = fixture.Services.CreateScope();
            var types = scope.ServiceProvider.GetRequiredService<IRepository<DocumentType>>();
            types.Remove((await types.GetByIdAsync(unit.Id))!);
            await types.SaveChangesAsync();
        }
        var exact = await seed.TypeAsync(CoreRecordTypes.UnitCode, "Другие единицы");
        Assert.NotEqual(unit.Id, exact.Id);

        using var log = new ProjectionWarnings();
        await using var restarted = fixture.WithWebHostBuilder(builder => builder.ConfigureLogging(logging => logging.AddProvider(log)));
        _ = restarted.Services;

        var warning = Assert.Single(log.Messages, message => message.Contains($"Справочник «{work.Code}»"));
        Assert.Contains("ожидает предварительной сверки", warning);
        Assert.Contains($"Поле «{CoreRecordTypes.UnitCode}» имеет несовместимый вид или цель ссылки.", warning);

        using var afterStartup = restarted.Services.CreateScope();
        var saved = await afterStartup.ServiceProvider.GetRequiredService<IRepository<DocumentType>>().GetByIdAsync(work.Id);
        Assert.NotNull(saved);
        var unitField = Assert.Single(DocumentTypeSchemaReader.OwnFields(saved.Schema), field => field.Key == CoreRecordTypes.UnitCode);
        Assert.Equal(unit.Id, unitField.TypeId);
    }

    [Fact]
    public async Task StartupReportsTheMissingUnitRootForALegacySchemaWithoutAStoredTarget()
    {
        await fixture.ResetDatabaseAsync();
        var seed = new WorkTypeSeed(fixture);
        await seed.TypeAsync("ДругоеНазначениеЕдиниц", CoreRecordTypes.Unit.Name);
        var work = await seed.TypeAsync(CoreRecordTypes.WorkTypeCode, "Прежний классификатор",
            """{"fields":[{"key":"Комментарий","type":"string"}]}""");

        using var log = new ProjectionWarnings();
        await using var restarted = fixture.WithWebHostBuilder(builder => builder.ConfigureLogging(logging => logging.AddProvider(log)));
        _ = restarted.Services;

        var warning = Assert.Single(log.Messages, message => message.Contains($"Справочник «{work.Code}»"));
        Assert.Contains("ожидает предварительной сверки", warning);
        Assert.Contains("Системный справочник единиц ещё не готов.", warning);

        using var scope = restarted.Services.CreateScope();
        var saved = await scope.ServiceProvider.GetRequiredService<IRepository<DocumentType>>().GetByIdAsync(work.Id);
        Assert.NotNull(saved);
        Assert.Equal("Комментарий", Assert.Single(DocumentTypeSchemaReader.OwnFields(saved.Schema)).Key);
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
