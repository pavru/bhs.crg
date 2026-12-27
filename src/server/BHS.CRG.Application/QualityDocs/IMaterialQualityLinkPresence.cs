namespace BHS.CRG.Application.QualityDocs;

public interface IMaterialQualityLinkPresence
{
    Task<bool> AnyAsync(CancellationToken ct);
}
