using BHS.CRG.Modules.Exchange;

namespace BHS.CRG.Modules.Plan.PositionProgress;

internal sealed record PositionFactPartWrite(Guid AssignmentId, decimal Volume);
internal sealed record PositionFactWrite(Guid? UnitId, IReadOnlyList<PositionFactPartWrite>? Parts);

internal sealed record PositionProgressPage(
    Guid ConstructionId, string State, string? Permission, bool CanAllocate, ActualWorksDiagnostics? Diagnostics,
    IReadOnlyList<PositionProgressRow> Items, string? Next);

internal sealed record PositionProgressRow(Guid RowId, Guid UnitId, decimal? Plan, decimal? Actual,
    decimal? Percent, string State, IReadOnlyList<PositionFactSummary> Facts);

internal sealed record PositionFactSummary(string Key, DateOnly Date, string Shift, Guid? SectionId, string? SectionName,
    Guid? UnitId, decimal Accepted, decimal Remaining, string State);

internal sealed record PositionFactView(PositionFactSummary Fact, string Version,
    IReadOnlyList<PositionFactTarget> Targets, IReadOnlyList<FactPart> Previous);

internal sealed record PositionFactTarget(Guid RevisionId, Guid RowId, Guid AssignmentId, string EstimateName,
    int Revision, string RowNumber, string RowName, decimal? Plan, bool Editable);
