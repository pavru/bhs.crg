namespace BHS.CRG.Modules.Ports;

/// <summary>Предыдущее значение у единственного подтверждённого события по выбранной записи модуля.</summary>
public sealed record ModuleActivityPreviousValue(string? Value);

public interface IModuleActivityHistory
{
    Task<ModuleActivityPreviousValue?> PreviousValueAsync(ModuleActivityAction action, string targetId,
        string after, DateTimeOffset since, CancellationToken ct);
}
