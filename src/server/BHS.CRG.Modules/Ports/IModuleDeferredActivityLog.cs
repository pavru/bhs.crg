namespace BHS.CRG.Modules.Ports;

/// <summary>Событие, сохранённое модулем вместе с действием для доставки после фиксации.</summary>
/// <param name="UseRequestChannel">Запись выполняется в том же запросе, который совершил действие.</param>
public sealed record ModuleDeferredActivity(
    Guid EventId, Guid? AuthorId, string AuthorName, DateTimeOffset OccurredAt,
    string TargetId, string TargetLabel, string After, bool UseRequestChannel = false);

/// <summary>Доставка записанного события с исходным автором и временем. Повтор того же ID безопасен.</summary>
public interface IModuleDeferredActivityLog
{
    Task RecordDeferredAsync(ModuleActivityAction action, ModuleDeferredActivity saved, CancellationToken ct = default);
}
