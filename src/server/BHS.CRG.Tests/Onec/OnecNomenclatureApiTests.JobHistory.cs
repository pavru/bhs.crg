using System.Net;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Domain.Jobs;
using BHS.CRG.Infrastructure.Onec;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Tests.Integration;
using BHS.CRG.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Onec;

public sealed partial class OnecNomenclatureApiTests
{
    [Fact]
    public async Task Jobs_and_Mcp_hide_old_attempts_after_history_permission_is_revoked()
    {
        var source = Guid.NewGuid();
        using var host = Host(source, new MetadataSource());
        using var owner = await GrantedSignIn.WithPermissionsAsync(host,
            CorePermissions.OnecRead, CorePermissions.CatalogRead, CorePermissions.OnecHistoryRead);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await PublishMatchesAsync(db, source);
        await SelectMatchSourceAsync(db, source);
        var settingsVersion = await db.OnecSettings.Select(row => row.Version).SingleAsync();
        var userId = UserIdOf(owner);
        var now = DateTimeOffset.UtcNow;
        var old = AddFailedAttempt("previous-attempt-failed", now.AddMinutes(-5));
        var latest = AddFailedAttempt("current-attempt-failed", now);
        await db.SaveChangesAsync();

        using var historical = await owner.GetAsync($"/api/jobs/{old}");
        Assert.Equal(HttpStatusCode.OK, historical.StatusCode);
        Assert.Contains("previous-attempt-failed", (await GetJobAsync(old)).GetRawText());

        await RevokePermissionsAsync(scope.ServiceProvider, owner, CorePermissions.OnecHistoryRead);

        using var forbiddenJournal = await owner.GetAsync(Root + "/attempts");
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenJournal.StatusCode);
        using var hiddenHistory = await owner.GetAsync($"/api/jobs/{old}");
        Assert.Equal(HttpStatusCode.NotFound, hiddenHistory.StatusCode);
        var hidden = await GetJobAsync(old);
        Assert.True(hidden.GetProperty("isError").GetBoolean());
        Assert.Equal((await GetJobAsync(Guid.NewGuid())).GetProperty("content").GetRawText(),
            hidden.GetProperty("content").GetRawText());

        using var current = await owner.GetAsync($"/api/jobs/{latest}");
        Assert.Equal(HttpStatusCode.OK, current.StatusCode);
        Assert.Contains("current-attempt-failed", (await GetJobAsync(latest)).GetRawText());

        var replacement = Guid.NewGuid();
        await PublishMatchesAsync(db, replacement);
        await SelectMatchSourceAsync(db, replacement);
        using var hiddenAfterSwitch = await owner.GetAsync($"/api/jobs/{latest}");
        Assert.Equal(HttpStatusCode.NotFound, hiddenAfterSwitch.StatusCode);
        Assert.True((await GetJobAsync(latest)).GetProperty("isError").GetBoolean());

        Task<JsonElement> GetJobAsync(Guid id) =>
            McpTestClient.CallAsync(owner, "tools/call", new { name = "get_job", arguments = new { jobId = id } });

        Guid AddFailedAttempt(string error, DateTimeOffset created)
        {
            var job = Job.Create(JobKind.OnecNomenclatureRefresh, userId, source, "Обмен с 1С");
            job.Fail(error);
            db.Jobs.Add(job);
            db.OnecAttempts.Add(new OnecAttempt
            {
                Id = Guid.NewGuid(), JobId = job.Id, SourceId = source, SettingsVersion = settingsVersion,
                Status = OnecAttemptStatus.Failed, ErrorCode = error, CreatedAt = created, FinishedAt = created
            });
            return job.Id;
        }
    }
}
