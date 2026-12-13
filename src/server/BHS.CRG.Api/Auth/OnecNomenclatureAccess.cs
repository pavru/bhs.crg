using System.Security.Claims;
using BHS.CRG.Infrastructure.Onec;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Modules;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;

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

    public Task<bool> CanRefreshAsync(Guid userId) => SatisfiesCurrentAsync(userId, RefreshPolicies);

    internal Task<bool> CanMatchAsync(Guid userId) =>
        SatisfiesCurrentAsync(userId, ReadPolicies.Concat(MatchPolicies));

    private async Task<bool> SatisfiesCurrentAsync(Guid userId, IEnumerable<string> policies)
    {
        // Пока операция ждала, роли могли измениться. Читаем их в свежем контексте, минуя кэш токена.
        using var scope = scopes.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await users.FindByIdAsync(userId.ToString());
        if (user is null) return false;
        var rights = await scope.ServiceProvider.GetRequiredService<EffectivePermissions>().OfAsync(user);
        return policies.All(policy => AppPolicies.PermissionCodes(policy)!.Any(rights.Contains));
    }
}
