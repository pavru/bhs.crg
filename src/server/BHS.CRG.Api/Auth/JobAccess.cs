using System.Security.Claims;
using BHS.CRG.Application.Jobs;
using BHS.CRG.Domain.Jobs;
using BHS.CRG.Infrastructure.Onec;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Modules;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Api.Auth;

internal static class JobAccess
{
    internal static bool IsOnec(JobDto job) => job.Kind == nameof(JobKind.OnecNomenclatureRefresh);

    // Владелец уже проверен IJobService. Только актуальное состояние 1С доступно без журнала.
    internal static async Task<bool> CanReadAsync(JobDto job, AppDbContext db,
        IAuthorizationService authorization, ClaimsPrincipal user, CancellationToken ct)
    {
        if (!IsOnec(job)) return true;
        if (!await CanReadOnecAsync(authorization, user)) return false;
        if (job.Status is nameof(JobStatus.Queued) or nameof(JobStatus.Running)) return true;
        if ((await authorization.AuthorizeAsync(user, AppPolicies.Permission(CorePermissions.OnecHistoryRead))).Succeeded)
            return true;

        var currentAttempts = db.OnecAttempts.Where(attempt =>
            db.OnecSettings.Any(setting => setting.SourceId == attempt.SourceId));
        var latestJobId = await OnecRefreshState.NewestAttempts(currentAttempts)
            .Select(attempt => attempt.JobId).FirstOrDefaultAsync(ct);
        return job.Id == latestJobId;
    }

    internal static Task<bool> CanReadOnecAsync(IAuthorizationService authorization, ClaimsPrincipal user)
        => OnecNomenclatureAccess.CanReadAsync(authorization, user);
}
