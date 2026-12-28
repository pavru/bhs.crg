using BHS.CRG.Application.QualityDocs;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Infrastructure.Persistence;

public sealed class MaterialQualityLinkPresence(AppDbContext db) : IMaterialQualityLinkPresence
{
    public Task<bool> AnyAsync(CancellationToken ct) => db.MaterialQualityLinks.AnyAsync(ct);
}
