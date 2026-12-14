namespace BHS.CRG.Infrastructure.Onec;

public interface IOnecRefreshAccess
{
    Task<bool> CanRefreshAsync(Guid userId);
}
