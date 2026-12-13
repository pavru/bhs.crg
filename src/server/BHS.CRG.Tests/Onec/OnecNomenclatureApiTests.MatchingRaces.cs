using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Infrastructure.Onec;
using BHS.CRG.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Onec;

public sealed partial class OnecNomenclatureApiTests
{
    [Theory]
    [InlineData("archive", "target-ineligible")]
    [InlineData("delete", "target-ineligible")]
    [InlineData("role", "target-role-unavailable")]
    [InlineData("publish", "generation-changed")]
    public async Task Matching_rechecks_the_committed_state_after_waiting(string change, string expected)
    {
        var source = Guid.NewGuid();
        var key = Guid.NewGuid();
        using var host = Host(source, new MetadataSource());
        using var client = await MatchOperatorAsync(host);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var card = await SeedMatchCardAsync(db, "Карточка для гонки");
        var generation = await PublishMatchesAsync(db, source, new OnecNode { RefKey = key });
        await SelectMatchSourceAsync(db, source);
        var path = MatchPath(source, generation, key);
        var seen = VersionOf(await client.GetFromJsonAsync<JsonElement>(path));

        await using var winner = await db.Database.BeginTransactionAsync();
        switch (change)
        {
            case "archive":
                await db.DomainObjects.Where(row => row.Id == card.Id)
                    .ExecuteUpdateAsync(set => set.SetProperty(row => row.ArchivedAt, DateTimeOffset.UtcNow));
                break;
            case "delete":
                db.DomainObjects.Remove(card);
                await db.SaveChangesAsync();
                break;
            case "role":
                // Фиксируем момент чтения семейства относительно уже взятой блокировки цели.
                await db.Database.ExecuteSqlAsync($"""
                    SELECT "Id" FROM domain_objects WHERE "Id" = {card.Id} FOR NO KEY UPDATE
                    """);
                var type = await db.DocumentTypes.SingleAsync(row => row.Id == card.CompositeTypeId);
                type.UpdateSchema(JsonDocument.Parse("""{"fields":[]}"""));
                await db.SaveChangesAsync();
                break;
            case "publish":
                await OnecRefreshState.LockSettingsAsync(db, CancellationToken.None);
                await PublishMatchesAsync(db, source);
                break;
        }

        var request = ChangeMatchAsync(client, path, card.Id, seen);
        await WaitForMatchLockAsync(db, request);
        await winner.CommitAsync();

        using var refusal = await request.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(HttpStatusCode.Conflict, refusal.StatusCode);
        Assert.Equal(expected, (await refusal.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        Assert.False(await db.OnecMatches.AnyAsync());
    }

    [Theory]
    [InlineData(false, CorePermissions.CatalogEdit)]
    [InlineData(true, CorePermissions.OnecNomenclatureMatch)]
    public async Task Matching_rejects_a_write_if_permission_is_revoked_while_waiting(bool delete, string permission)
    {
        var source = Guid.NewGuid();
        var key = Guid.NewGuid();
        using var host = Host(source, new MetadataSource());
        using var client = await MatchOperatorAsync(host);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var card = await SeedMatchCardAsync(db, "Карточка для проверки отзыва");
        var generation = await PublishMatchesAsync(db, source, new OnecNode { RefKey = key });
        await SelectMatchSourceAsync(db, source);
        var path = MatchPath(source, generation, key);
        var seen = VersionOf(await client.GetFromJsonAsync<JsonElement>(path));
        if (delete)
        {
            using var linked = await ChangeMatchAsync(client, path, card.Id, seen);
            linked.EnsureSuccessStatusCode();
            seen = VersionOf(await linked.Content.ReadFromJsonAsync<JsonElement>());
        }

        await using var winner = await db.Database.BeginTransactionAsync();
        if (delete)
            await OnecRefreshState.LockSettingsAsync(db, CancellationToken.None);
        else
            await db.Database.ExecuteSqlAsync($"""
                SELECT "Id" FROM domain_objects WHERE "Id" = {card.Id} FOR NO KEY UPDATE
                """);

        var request = ChangeMatchAsync(client, path, delete ? null : card.Id, seen);
        await WaitForMatchLockAsync(db, request);
        using (var revocation = host.Services.CreateScope())
            await RevokePermissionsAsync(revocation.ServiceProvider, client, permission);
        await winner.CommitAsync();

        using var denied = await request.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        var detail = await client.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal(seen, VersionOf(detail));
        Assert.Equal(delete, detail.GetProperty("hasMatch").GetBoolean());
        if (delete) Assert.Equal(card.Id, TargetIdOf(detail));
    }

    private static async Task WaitForMatchLockAsync(AppDbContext db, Task<HttpResponseMessage> request)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (await db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM pg_locks
            WHERE NOT granted AND pg_backend_pid() = ANY (pg_blocking_pids(pid))
            """).SingleAsync(deadline.Token) == 0)
        {
            Assert.False(request.IsCompleted, "Запись связи завершилась до освобождения блокировки.");
            await Task.Delay(50, deadline.Token);
        }
    }
}
