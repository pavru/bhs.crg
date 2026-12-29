using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using BHS.CRG.Api.Modules;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Modules;
using BHS.CRG.Modules.Ports;
using BHS.CRG.Modules.Work;
using BHS.CRG.Tests.Integration;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace BHS.CRG.Tests.Work;

[Collection(AssignmentHost.Collection)]
public sealed class WorkSchemaCompatibilityTests(AssignmentHost fixture) : IAsyncLifetime
{
    private readonly WorkTypeSeed seed = new(fixture);

    public Task InitializeAsync() => fixture.ResetDatabaseAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData("""{"key":"Код","type":"number","tags":["identity:1"]}""", "Код")]
    [InlineData("""{"key":"Шифр","type":"string","tags":["identity:1"]}""", "Шифр")]
    [InlineData("""
        {"key":"Шифр","type":"string","tags":["identity:1"]},
        {"key":"Описание","type":"string","tags":["identity:2"]}
        """, "Шифр")]
    public async Task PreviousProjectionFindsLegacyWorkLookupConflicts(string fields, string key)
    {
        var unit = await seed.TypeAsync(CoreRecordTypes.UnitCode, "Прежние единицы");
        var legacy = await seed.TypeAsync(CoreRecordTypes.WorkTypeCode, "Старый вид работы",
            $$"""{"fields":[{{fields}}]}""");
        var original = new[] { legacy };
        var before = PreviousConflicts(original, original);
        Assert.Empty(before);
        var after = PreviousConflicts([legacy, unit], original);
        var conflict = Assert.Single(after);
        Assert.Equal(CoreRecordTypes.WorkTypeCode, conflict.Code);
        Assert.Contains(key, conflict.Reason);
        Assert.Equal(SchemaEditLevel.Open, legacy.EditLevel);
        using var expected = JsonDocument.Parse($$"""{"fields":[{{fields}}]}""");
        Assert.True(JsonElement.DeepEquals(expected.RootElement, legacy.Schema.RootElement));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PreviousProjectionChecksVariantAndLineDetailsInStartupOrder(bool variant)
    {
        var unit = await seed.TypeAsync(CoreRecordTypes.UnitCode, "Прежние единицы");
        using var empty = JsonDocument.Parse("""{"fields":[]}""");
        var blocked = variant
            ? DocumentType.Create("Старый вариант", CoreRecordTypes.WorkVariantCode,
                DocumentTypeKind.Document, null, empty, TypeOwner.Core, TypeVisibility.Shared)
            : DocumentType.Create("Старые сведения", WorkRecordTypes.LineDetailsCode,
                DocumentTypeKind.Composite, null, empty, WorkModule.ModuleCode, TypeVisibility.Shared);

        var conflict = Assert.Single(PreviousConflicts([unit, blocked], [blocked]));
        Assert.Equal(blocked.Code, conflict.Code);
        Assert.Contains(variant ? "родом" : "носитель", conflict.Reason);
        Assert.Equal(SchemaEditLevel.Open, blocked.EditLevel);
    }

    [Fact]
    public async Task IsInitialTypeKeepsTheSavedCompatibleTargetAndComparesTheWholeSchema()
    {
        var oldUnit = await seed.TypeAsync(CoreRecordTypes.UnitCode.ToLowerInvariant(), "Старые единицы");
        var spec = CoreRecordTypes.WorkType;
        var work = (await seed.SendAsync(new ProjectModuleTypeCommand(spec)))!;
        Assert.True(ModuleTypeProjectionHandler.IsInitialType(work, spec, [oldUnit, work]));

        var exact = await seed.TypeAsync(CoreRecordTypes.UnitCode, "Новые единицы");
        var other = await seed.TypeAsync("Тара", "Тара");
        var all = new[] { oldUnit, exact, other, work };
        Assert.True(ModuleTypeProjectionHandler.IsInitialType(work, spec, all));
        Assert.False(ModuleTypeProjectionHandler.IsInitialType(work, spec, [exact, other, work]));

        var changedField = EditWorkSchema(work, fields => fields[0]!["title"] = "Пользовательский код");
        Assert.False(ModuleTypeProjectionHandler.IsInitialType(changedField, spec, all));
        var extended = EditWorkSchema(work, fields => fields.Add(JsonNode.Parse("""{"key":"Новое","type":"string"}""")));
        Assert.False(ModuleTypeProjectionHandler.IsInitialType(extended, spec, all));
        var wrongTarget = EditWorkSchema(work, fields =>
            fields.Single(field => field!["key"]!.GetValue<string>() == CoreRecordTypes.UnitCode)!["typeId"] = other.Id.ToString());
        Assert.False(ModuleTypeProjectionHandler.IsInitialType(wrongTarget, spec, all));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartupKeepsLegacyLineDetailsAndTheModulePortOnlyFindsACompatibleType(bool legacy)
    {
        await seed.TypeAsync(CoreRecordTypes.UnitCode, "Прежние единицы");
        var old = legacy ? await seed.SendAsync(new CreateDocumentTypeCommand("Старые сведения строки",
            WorkRecordTypes.LineDetailsCode, DocumentTypeKind.Composite, null,
            JsonDocument.Parse("""{"fields":[{"key":"ПрежниеСведения","type":"string"}]}"""), WorkModule.ModuleCode)) : null;

        Guid? previous = null;
        int[]? previousEfWarnings = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var logs = new StartupWarnings();
            await using var restarted = fixture.WithWebHostBuilder(builder =>
                builder.ConfigureLogging(logging => logging.AddProvider(logs)));
            using var scope = restarted.Services.CreateScope();
            var repository = scope.ServiceProvider.GetRequiredService<IRepository<DocumentType>>();
            var type = Assert.Single(await repository.FindAsync(candidate =>
                candidate.Code == WorkRecordTypes.LineDetailsCode));
            var port = scope.ServiceProvider.GetRequiredService<IModuleTypes>();
            Assert.Equal(legacy ? (Guid?)null : type.Id, await port.FindAsync(WorkRecordTypes.LineDetailsCode));
            var efWarnings = logs.Events.Where(log => log.Category.StartsWith("Microsoft.EntityFrameworkCore.",
                StringComparison.Ordinal)).Select(log => log.Event.Id).Order().ToArray();
            Assert.DoesNotContain(RelationalEventId.PendingModelChangesWarning.Id, efWarnings);
            if (previousEfWarnings is not null) Assert.Equal(previousEfWarnings, efWarnings);
            previousEfWarnings = efWarnings;
            if (previous is not null) Assert.Equal(previous.Value, type.Id);
            previous = type.Id;

            if (old is not null)
            {
                Assert.Equal(old.Id, type.Id);
                Assert.True(JsonElement.DeepEquals(old.Schema.RootElement, type.Schema.RootElement));
                Assert.Single(logs.Events, log => log.Message.Contains(WorkRecordTypes.LineDetailsCode)
                    && log.Message.Contains("Сохранённая схема остаётся в силе."));
            }
        }
    }

    private IReadOnlyList<(string Code, string Reason)> PreviousConflicts(
        IReadOnlyList<DocumentType> current, IReadOnlyList<DocumentType> previous)
    {
        using var scope = fixture.Services.CreateScope();
        var services = scope.ServiceProvider;
        return ModuleTypeProjectionHandler.PreviousCatalogConflicts(
            ModuleTypeProjector.PreviousCatalogSpecs(services.GetRequiredService<ModuleRegistry>()),
            current, services.GetRequiredService<TagCatalog>(), previous);
    }

    private static DocumentType EditWorkSchema(DocumentType type, Action<JsonArray> edit)
    {
        var schema = JsonNode.Parse(type.Schema.RootElement.GetRawText())!;
        edit(schema["fields"]!.AsArray());
        return type.WithSchema(JsonDocument.Parse(schema.ToJsonString()));
    }

    private sealed class StartupWarnings : ILoggerProvider
    {
        public ConcurrentQueue<(string Category, EventId Event, string Message)> Events { get; } = new();
        public ILogger CreateLogger(string categoryName) =>
            categoryName == typeof(ModuleTypeProjector).FullName
            || categoryName.StartsWith("Microsoft.EntityFrameworkCore.", StringComparison.Ordinal)
                ? new WarningLogger(categoryName, Events) : NullLogger.Instance;

        public void Dispose() { }

        private sealed class WarningLogger(string categoryName,
            ConcurrentQueue<(string Category, EventId Event, string Message)> events) : ILogger
        {
            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel)) events.Enqueue((categoryName, eventId, formatter(state, exception)));
            }
        }
    }
}
