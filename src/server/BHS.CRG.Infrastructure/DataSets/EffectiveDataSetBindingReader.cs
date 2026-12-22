using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Domain.DataSets;
using BHS.CRG.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Infrastructure.DataSets;

public sealed class EffectiveDataSetBindingReader(AppDbContext db) : IEffectiveDataSetBindingReader
{
    public async Task<IReadOnlyList<DataSetBinding>> ReadAsync(CancellationToken ct)
    {
        var bindings = await db.DataSetBindings.AsNoTracking().InBindingOrder().ToListAsync(ct);
        return bindings.GroupBy(binding => binding.OwnerId).SelectMany(ownerBindings =>
        {
            var ordered = ownerBindings.ToArray();
            var overridden = DataSetBindingOrder.Overridden(ordered);
            return ordered.Where(binding => !overridden.ContainsKey(binding.Id));
        }).ToArray();
    }
}
