using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Modules.Ports;

namespace BHS.CRG.Api.Modules.Ports;

internal sealed class ModuleInstanceIdentityPort(InstanceIdentityStore store) : IModuleInstanceIdentity
{
    public async Task<Guid> ReadAsync(CancellationToken ct) => (await store.ReadAsync(ct)).InstanceId;

    public async Task<Guid?> ReadForUpgradeAsync(CancellationToken ct) =>
        await store.ReadAsync(ct) is { Version: 1 } initial ? initial.InstanceId : null;
}
