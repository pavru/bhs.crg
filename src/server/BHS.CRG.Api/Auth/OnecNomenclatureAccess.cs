using System.Security.Claims;
using BHS.CRG.Infrastructure.Onec;
using BHS.CRG.Modules;
using Microsoft.AspNetCore.Authorization;

namespace BHS.CRG.Api.Auth;

// Прежние разрешения участвуют только в политиках номенклатуры.
internal sealed class OnecNomenclatureAccess(IServiceScopeFactory scopes) : IOnecRefreshAccess
{
    private static readonly string[] ReadCodes = [CorePermissions.OnecRead, CorePermissions.OnecNomenclatureRead];
    private static readonly string[] RefreshCodes = [CorePermissions.OnecRefresh, CorePermissions.OnecNomenclatureRefresh];
    private static readonly string[] MatchCodes = [CorePermissions.OnecMatch, CorePermissions.OnecNomenclatureMatch];

    internal static readonly string ReadOperationPolicy = AppPolicies.AnyPermission(ReadCodes);
    internal static readonly string[] ReadPolicies =
        [ReadOperationPolicy, AppPolicies.Permission(CorePermissions.CatalogRead)];
    internal static readonly string RefreshOperationPolicy = AppPolicies.AnyPermission(RefreshCodes);
    private static readonly string[] RefreshPolicies =
        [.. ReadPolicies, RefreshOperationPolicy, AppPolicies.Permission(CorePermissions.CatalogEdit)];
    internal static readonly string[] MatchPolicies =
        [AppPolicies.AnyPermission(MatchCodes), AppPolicies.Permission(CorePermissions.CatalogEdit)];

    internal static Task<bool> CanReadAsync(IAuthorizationService authorization, ClaimsPrincipal user) =>
        SatisfiesAsync(ReadPolicies, authorization, user);

    internal static async Task<bool> CanReadScopeAsync(OnecSnapshotScope scope, IAuthorizationService authorization,
        ClaimsPrincipal user)
    {
        if ((scope & OnecSnapshotScope.Stock) != 0 && !await CanReadAsync(authorization, user))
            return false;
        if ((scope & ~OnecSnapshotScope.Stock) == 0)
            return scope != OnecSnapshotScope.None;
        if (!(await authorization.AuthorizeAsync(user, AppPolicies.Permission(CorePermissions.OnecRead))).Succeeded)
            return false;
        if ((scope & OnecSnapshotScope.Projects) != 0 &&
            !(await authorization.AuthorizeAsync(user, AppPolicies.Permission(CorePermissions.ConstructionsRead))).Succeeded)
            return false;
        return (scope & (OnecSnapshotScope.WorkTypes | OnecSnapshotScope.Units)) == 0 ||
            (await authorization.AuthorizeAsync(user, AppPolicies.Permission(CorePermissions.CatalogRead))).Succeeded;
    }

    private static async Task<bool> SatisfiesAsync(string[] policies, IAuthorizationService authorization, ClaimsPrincipal user)
    {
        foreach (var policy in policies)
            if (!(await authorization.AuthorizeAsync(user, policy)).Succeeded) return false;
        return true;
    }

    public async Task<OnecSnapshotScope> RefreshScopeAsync(Guid userId)
    {
        using var scope = scopes.CreateScope();
        var effective = scope.ServiceProvider.GetRequiredService<EffectivePermissions>();
        var rights = await effective.OfAsync(userId);
        var result = SatisfiesPolicies(rights, RefreshPolicies) ? OnecSnapshotScope.Stock : OnecSnapshotScope.None;
        if (!rights.Contains(CorePermissions.OnecRead) || !rights.Contains(CorePermissions.OnecRefresh))
            return result;
        if (rights.Contains(CorePermissions.CatalogRead) && rights.Contains(CorePermissions.WorkTypesEdit))
            result |= OnecSnapshotScope.WorkTypes;
        if (rights.Contains(CorePermissions.ConstructionsRead) && rights.Contains(CorePermissions.ConstructionsEdit))
            result |= OnecSnapshotScope.Projects;
        if (rights.Contains(CorePermissions.CatalogRead) && rights.Contains(CorePermissions.UnitsEdit))
            result |= OnecSnapshotScope.Units;
        return result;
    }

    // Identity в scope запроса использует тот же AppDbContext, что открытая транзакция.
    internal static async Task<bool> CanMatchAsync(Guid userId, EffectivePermissions effective) =>
        SatisfiesPolicies(await effective.OfAsync(userId), ReadPolicies.Concat(MatchPolicies));

    private static bool SatisfiesPolicies(IReadOnlyCollection<string> rights, IEnumerable<string> policies) =>
        policies.All(policy => AppPolicies.PermissionCodes(policy)!.Any(rights.Contains));
}
