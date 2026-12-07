using System.Collections.Concurrent;
using BHS.CRG.Api.Auth;
using BHS.CRG.Api.Modules;
using BHS.CRG.Modules;
using BHS.CRG.Modules.Access;
using BHS.CRG.Modules.Exchange;
using BHS.CRG.Modules.Ports;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BHS.CRG.Tests.Common;

/// <summary>Поставщик синтетического факта для отдельного тестового состава (STG-6.1).</summary>
internal sealed class ActualWorksProbeModule : IAppModule
{
    internal const string ModuleCode = "work";
    internal const string FactsRead = "work.facts.read";
    internal const string WorkAccess = "work.probe.read";

    public string Code => ModuleCode;
    public string Title => "Учёт работ";
    public IReadOnlyList<string> RoutePrefixes => [];
    public IReadOnlyList<AppPermission> Permissions =>
        [new(FactsRead, "читать факт", "принятые объёмы пробного модуля", ReadAll: ReadAllMark.Out("право контракта"), Contract: true),
        new(WorkAccess, "открыть модуль", "ворота пробного модуля", ReadAll: ReadAllMark.Out("право пробы"))];

    public void RegisterServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<ActualWorksProbeData>();
        services.AddModuleContract<IActualWorks, ActualWorksProbe>(Code);
        services.AddModuleContract<IEstimateActualWorks, EstimateActualWorksProbe>(Code);
        services.AddModuleContract<IWorkProductivity, WorkProductivityProbe>(Code);
    }

    public void MapEndpoints(IEndpointRouteBuilder endpoints) { }

    public Task InitializeAsync(IServiceProvider services, CancellationToken ct) => Task.CompletedTask;

    internal static void Enable(IServiceCollection services)
    {
        var existing = (ModuleRegistry)services.Single(s => s.ServiceType == typeof(ModuleRegistry)).ImplementationInstance!;
        var probe = new ActualWorksProbeModule();
        var registry = new ModuleRegistry([.. existing.Enabled, probe], [.. existing.Disabled.Where(m => m.Code != probe.Code)]);
        services.RemoveAll<ModuleRegistry>();
        services.RemoveAll<IEnabledModules>();
        services.RemoveAll<PermissionCatalog>();
        services.AddSingleton(registry);
        services.AddSingleton<IEnabledModules>(registry);
        services.AddSingleton(new PermissionCatalog([.. CorePermissions.All, .. registry.Enabled.SelectMany(m => m.Permissions)]));
        probe.RegisterServices(services, new ConfigurationBuilder().Build());
    }
}

/// <summary>У пробы есть только заданные объёмы. Настоящую выработку проверяет WorkProductivityTests.</summary>
internal sealed class WorkProductivityProbe : IWorkProductivity
{
    public IReadOnlyList<string> AnswerPermissions => [ActualWorksProbeModule.FactsRead];

    public Task<IReadOnlyDictionary<WorkProductivityQuery, ContractAnswer<WorkProductivityAnswer>>> ReadManyAsync(
        ModuleReader reader, IReadOnlyCollection<WorkProductivityQuery> queries, CancellationToken ct = default)
    {
        var refusal = ContractAnswer.Refusal<WorkProductivityAnswer>(reader, [.. AnswerPermissions]);
        IReadOnlyDictionary<WorkProductivityQuery, ContractAnswer<WorkProductivityAnswer>> answers =
            queries.Distinct().ToDictionary(query => query, query => refusal
                ?? ContractAnswer.Shown(new WorkProductivityAnswer(query.UnitId, new(10, 2), "too-little-data", [])));
        return Task.FromResult(answers);
    }
}

internal sealed class ActualWorksProbeData
{
    internal ConcurrentDictionary<Guid, ActualWorksAnswer> Facts { get; } = new();
    internal ConcurrentDictionary<Guid, EstimateActualWorksAnswer> EstimateFacts { get; } = new();
    internal ConcurrentDictionary<Guid, Action> AfterEstimateRead { get; } = new();
}

internal sealed class EstimateActualWorksProbe(ActualWorksProbeData data) : IEstimateActualWorks
{
    public IReadOnlyList<string> AnswerPermissions => [ActualWorksProbeModule.FactsRead];

    public Task<ContractAnswer<EstimateActualWorksAnswer>> ReadForEstimateAsync(
        ModuleReader reader, ActualWorksQuery query, CancellationToken ct = default)
    {
        if (ContractAnswer.Refusal<EstimateActualWorksAnswer>(reader, [.. AnswerPermissions]) is { } refusal)
            return Task.FromResult(refusal);
        var snapshot = data.EstimateFacts.GetValueOrDefault(query.ConstructionId)
            ?? new EstimateActualWorksAnswer([], new(new(query.ConstructionId, query.From, query.To), 0, 0, [], 0, 0));
        if (data.AfterEstimateRead.TryRemove(query.ConstructionId, out var afterRead)) afterRead();
        return Task.FromResult(ContractAnswer.Shown(snapshot));
    }
}

internal sealed class ActualWorksProbe(ActualWorksProbeData data) : IActualWorks
{
    public IReadOnlyList<string> AnswerPermissions => [ActualWorksProbeModule.FactsRead];

    public Task<ContractAnswer<ActualWorksAnswer>> ReadAsync(
        ModuleReader reader, ActualWorksQuery query, CancellationToken ct = default)
    {
        if (ContractAnswer.Refusal<ActualWorksAnswer>(reader, [.. AnswerPermissions]) is { } refusal)
            return Task.FromResult(refusal);

        var scope = new ActualWorksScope(query.ConstructionId, query.From, query.To);
        var seeded = data.Facts.GetValueOrDefault(query.ConstructionId)
            ?? new ActualWorksAnswer([], new(scope, 0, 0, [], 0, 0));
        var rows = seeded.Items.Where(row =>
            (query.SectionId is null || query.SectionId == row.SectionId) &&
            (query.PlanItemIds is null || query.PlanItemIds.Contains(row.PlanItemId)) &&
            (query.From is null || query.From <= row.Date) && (query.To is null || query.To >= row.Date));
        return Task.FromResult(ContractAnswer.Shown(seeded with { Items = rows.ToArray(), Diagnostics = seeded.Diagnostics with { Scope = scope } }));
    }
}
