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

    internal static readonly string[] ReadPolicies =
        [AppPolicies.AnyPermission(ReadCodes), AppPolicies.Permission(CorePermissions.CatalogRead)];
    internal static readonly string[] RefreshPolicies =
        [.. ReadPolicies, AppPolicies.AnyPermission(RefreshCodes), AppPolicies.Permission(CorePermissions.CatalogEdit)];
    internal static readonly string[] MatchPolicies =
        [AppPolicies.AnyPermission(MatchCodes), AppPolicies.Permission(CorePermissions.CatalogEdit)];

    internal static Task<bool> CanReadAsync(IAuthorizationService authorization, ClaimsPrincipal user) =>
        SatisfiesAsync(ReadPolicies, authorization, user);

    internal static Task<bool> CanRefreshAsync(IAuthorizationService authorization, ClaimsPrincipal user) =>
        SatisfiesAsync(RefreshPolicies, authorization, user);

    private static async Task<bool> SatisfiesAsync(string[] policies, IAuthorizationService authorization, ClaimsPrincipal user)
    {
        foreach (var policy in policies)
            if (!(await authorization.AuthorizeAsync(user, policy)).Succeeded) return false;
        return true;
    }

    public async Task<bool> CanRefreshAsync(Guid userId)
    {
        using var scope = scopes.CreateScope();
        var effective = scope.ServiceProvider.GetRequiredService<EffectivePermissions>();
        return SatisfiesPolicies(await effective.OfAsync(userId), RefreshPolicies);
    }

    // Identity в scope запроса использует тот же AppDbContext, что открытая транзакция.
    internal static async Task<bool> CanMatchAsync(Guid userId, EffectivePermissions effective) =>
        SatisfiesPolicies(await effective.OfAsync(userId), ReadPolicies.Concat(MatchPolicies));

    private static bool SatisfiesPolicies(IReadOnlyCollection<string> rights, IEnumerable<string> policies) =>
        policies.All(policy => AppPolicies.PermissionCodes(policy)!.Any(rights.Contains));
}
