using System.Security.Claims;
using BHS.CRG.Application.Jobs;
using BHS.CRG.Domain.Jobs;
using BHS.CRG.Modules;
using Microsoft.AspNetCore.Authorization;

namespace BHS.CRG.Api.Auth;

internal static class JobAccess
{
    internal static bool IsOnec(JobDto job) => job.Kind == nameof(JobKind.OnecNomenclatureRefresh);

    // Владелец уже проверен IJobService. Право 1С применяется к чтению и через REST, и через MCP.
    internal static async Task<bool> CanReadAsync(JobDto job, IAuthorizationService authorization, ClaimsPrincipal user)
        => !IsOnec(job) || await CanReadOnecAsync(authorization, user);

    internal static async Task<bool> CanReadOnecAsync(IAuthorizationService authorization, ClaimsPrincipal user)
        => (await authorization.AuthorizeAsync(user, AppPolicies.Permission(CorePermissions.OnecNomenclatureRead))).Succeeded;
}
