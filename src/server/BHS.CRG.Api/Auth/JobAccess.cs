using System.Security.Claims;
using System.Text.Json;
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
        var scope = await OnecJobScopeAsync(job.Id, db, ct);
        if (!await OnecNomenclatureAccess.CanReadScopeAsync(scope, authorization, user)) return false;
        if (job.Status is nameof(JobStatus.Queued) or nameof(JobStatus.Running)) return true;
        if ((await authorization.AuthorizeAsync(user, AppPolicies.Permission(CorePermissions.OnecHistoryRead))).Succeeded)
            return true;

        var currentAttempts = OnecRefreshState.NewestAttempts(db.OnecAttempts.Where(attempt =>
            db.OnecSettings.Any(setting => setting.SourceId == attempt.SourceId)));
        foreach (var direction in Enum.GetValues<OnecSnapshotScope>())
        {
            if ((scope & direction) == 0) continue;
            var latestJobId = await currentAttempts.Where(attempt => (attempt.Scope & direction) != 0)
                .Select(attempt => attempt.JobId).FirstOrDefaultAsync(ct);
            if (job.Id == latestJobId) return true;
        }
        return false;
    }

    internal static async Task<OnecSnapshotScope> OnecJobScopeAsync(Guid id, AppDbContext db, CancellationToken ct)
    {
        var scope = await db.OnecAttempts.Where(attempt => attempt.JobId == id)
            .Select(attempt => (OnecSnapshotScope?)attempt.Scope).SingleOrDefaultAsync(ct);
        if (scope is not null) return scope.Value;

        // Полная копия заменяет журнал попыток. Персональная задача сохраняет исходный охват,
        // а старые задачи без охвата относились только к номенклатуре.
        var payload = await db.Jobs.Where(job => job.Id == id).Select(job => job.Payload).SingleOrDefaultAsync(ct);
        if (payload is null) return OnecSnapshotScope.Stock;
        try
        {
            using var document = JsonDocument.Parse(payload);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return OnecSnapshotScope.None;
            if (!document.RootElement.TryGetProperty("scope", out var value)) return OnecSnapshotScope.Stock;
            const OnecSnapshotScope known = OnecSnapshotScope.Stock | OnecSnapshotScope.WorkTypes |
                OnecSnapshotScope.Projects | OnecSnapshotScope.Units;
            return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var mask) && (mask & ~(int)known) == 0
                ? (OnecSnapshotScope)mask : OnecSnapshotScope.None;
        }
        catch (JsonException)
        {
            return OnecSnapshotScope.None;
        }
    }
}
