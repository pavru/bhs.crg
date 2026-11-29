namespace BHS.CRG.Modules.Ports;

/// <summary>Идентификатор экземпляра, действующий на момент чтения.</summary>
public interface IModuleInstanceIdentity
{
    Task<Guid> ReadAsync(CancellationToken ct);

    /// <summary>Идентичность для допусков, выделенных первой миграцией, до любой явной смены.</summary>
    Task<Guid?> ReadForUpgradeAsync(CancellationToken ct);
}
