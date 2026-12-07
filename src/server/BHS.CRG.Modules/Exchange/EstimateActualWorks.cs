using BHS.CRG.Modules.Access;

namespace BHS.CRG.Modules.Exchange;

[ModuleContract("work", "Принятый объём для разноски по смете")]
public interface IEstimateActualWorks
{
    IReadOnlyList<string> AnswerPermissions { get; }

    Task<ContractAnswer<EstimateActualWorksAnswer>> ReadForEstimateAsync(
        ModuleReader reader, ActualWorksQuery query, CancellationToken ct = default);
}

public sealed record EstimateActualWorksAnswer(
    IReadOnlyList<EstimateActualWork> Items, ActualWorksDiagnostics Diagnostics);

/// <summary>Одна адресная часть либо общий остаток за смену. Fingerprint относится к составу этой части.</summary>
public sealed record EstimateActualWork(ActualWork Work, Guid? ScheduleWorkId, string Fingerprint, bool NeedsReview);
