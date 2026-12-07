using BHS.CRG.Application.Common;
using BHS.CRG.Modules.Ports;

namespace BHS.CRG.Api.Modules.Ports;

internal sealed class ModuleCatalogReferenceGuard(IServiceScopeFactory scopes) : IModuleCatalogReferenceGuard
{
    public async Task<IAsyncDisposable?> HoldActiveAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        var scope = scopes.CreateAsyncScope();
        ILockedObjects? held = null;
        var acquired = false;
        try
        {
            IDomainObjectRepository records = scope.ServiceProvider.GetRequiredService<IDomainObjectRepository>();
            held = await records.ReadForUpdateAsync(ids, ct);
            if (held.Objects.Count != ids.Distinct().Count() || held.Objects.Any(x => x.IsArchived || x.Facet is not null))
                return null;
            acquired = true;
            return new HeldRecords(scope, held);
        }
        finally
        {
            if (!acquired)
            {
                try { if (held is not null) await held.DisposeAsync(); }
                finally { await scope.DisposeAsync(); }
            }
        }
    }

    private sealed class HeldRecords(AsyncServiceScope scope, ILockedObjects held) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try { await held.DisposeAsync(); }
            finally { await scope.DisposeAsync(); }
        }
    }
}
