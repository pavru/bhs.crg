namespace BHS.CRG.Infrastructure.Onec;

public interface IOnecRefreshAccess
{
    Task<OnecSnapshotScope> RefreshScopeAsync(Guid userId);
}
