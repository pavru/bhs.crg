namespace BHS.CRG.Modules.Ports;

/// <summary>Удерживает действующие карточки справочников до фиксации новых ссылок модуля.</summary>
public interface IModuleCatalogReferenceGuard
{
    /// <returns>Блокировка или <c>null</c>, если среди записей есть недействующая.</returns>
    Task<IAsyncDisposable?> HoldActiveAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default);
}
