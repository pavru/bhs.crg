using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Infrastructure.Onec;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Onec;

public sealed partial class OnecNomenclatureApiTests
{
    [Fact]
    public async Task Managed_switch_and_return_isolate_equal_keys_and_discard_a_late_refresh()
    {
        await using var first = await OnecSettingsPublication.StartAsync("First product");
        await using var second = await OnecSettingsPublication.StartAsync("Second product");
        using var admin = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.SystemManage);
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.OnecNomenclatureRead,
            CorePermissions.OnecNomenclatureRefresh, CorePermissions.OnecNomenclatureMatch, CorePermissions.CatalogRead, CorePermissions.CatalogEdit);
        var initial = await ReadSettingsAsync(admin);
        var configured = await SaveAsync(admin, Version(initial), Draft("save", first.Root));
        var firstId = configured.GetProperty("sourceId").GetGuid();
        var active = await SaveAsync(admin, Version(configured), new { operation = "enable" });
        var firstStatus = await AwaitRefreshAsync(editor, await StartRefreshAsync(editor));
        var firstGeneration = firstStatus.GetProperty("generationId").GetGuid();

        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var key = OnecSettingsPublication.ProductId;
        var card = await SeedMatchCardAsync(db, "Локальная карточка");
        var firstPath = MatchPath(firstId, firstGeneration, key);
        var firstDetail = await editor.GetFromJsonAsync<JsonElement>(firstPath);
        using var assignment = await ChangeMatchAsync(editor, firstPath, card.Id, VersionOf(firstDetail));
        assignment.EnsureSuccessStatusCode();

        var edited = await SaveAsync(admin, Version(active), Draft("save", second.Root));
        Assert.Equal(firstId, edited.GetProperty("sourceId").GetGuid());
        Assert.True(edited.GetProperty("enabled").GetBoolean());
        Assert.Equal(firstGeneration, (await editor.GetFromJsonAsync<JsonElement>(Root + "/status")).GetProperty("generationId").GetGuid());

        second.HoldFullRead = true;
        var pending = await StartRefreshAsync(editor);
        try
        {
            await second.Reading.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.All(await Task.WhenAll(StartRefreshAsync(editor), StartRefreshAsync(editor)), id => Assert.Equal(pending, id));
            Assert.Equal(HttpStatusCode.OK, (await CheckAsync(admin, Version(edited), Draft("replace", first.Root))).StatusCode);
            var switched = await SaveAsync(admin, Version(edited), Draft("replace", second.Root));
            var secondId = switched.GetProperty("sourceId").GetGuid();
            Assert.NotEqual(firstId, secondId);
            Assert.False(switched.GetProperty("enabled").GetBoolean());
            Assert.Equal(JsonValueKind.Null,
                (await editor.GetFromJsonAsync<JsonElement>(Root + "/status")).GetProperty("generationId").ValueKind);
            second.Release.TrySetResult();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            while (!await db.OnecAttempts.AnyAsync(a => a.Id == pending && a.FinishedAt != null, timeout.Token))
                await Task.Delay(50, timeout.Token);
            var late = await db.OnecAttempts.AsNoTracking().SingleAsync(a => a.Id == pending, timeout.Token);
            Assert.Equal(OnecAttemptStatus.Failed, late.Status);
            Assert.Equal("settings-changed", late.ErrorCode);
            Assert.Equal(firstGeneration, await db.OnecSources.Where(s => s.Id == firstId).Select(s => s.CurrentGenerationId)
                .SingleAsync(timeout.Token));

            var enabled = await SaveAsync(admin, Version(switched), new { operation = "enable" });
            var secondStatus = await AwaitRefreshAsync(editor, await StartRefreshAsync(editor));
            var secondGeneration = secondStatus.GetProperty("generationId").GetGuid();
            Assert.NotEqual(firstGeneration, secondGeneration);
            var secondDetail = await editor.GetFromJsonAsync<JsonElement>(MatchPath(secondId, secondGeneration, key));
            Assert.False(secondDetail.GetProperty("hasMatch").GetBoolean());
            var secondSnapshot = await editor.GetFromJsonAsync<JsonElement>(Root + "/snapshot");
            Assert.Equal("Second product", secondSnapshot.GetProperty("items")[0].GetProperty("description").GetString());

            var returned = await SaveAsync(admin, Version(enabled), Draft("return", first.Root, sourceId: firstId));
            Assert.Equal(firstId, returned.GetProperty("sourceId").GetGuid());
            Assert.False(returned.GetProperty("enabled").GetBoolean());
            Assert.True((await editor.GetFromJsonAsync<JsonElement>(firstPath)).GetProperty("hasMatch").GetBoolean());
            Assert.Equal(2, await db.OnecGenerations.CountAsync(timeout.Token));
            Assert.Equal(2, await db.OnecAttempts.CountAsync(a => a.SourceId == firstId, timeout.Token));
            Assert.Equal(1, await db.OnecAttempts.CountAsync(a => a.SourceId == secondId, timeout.Token));
        }
        finally
        {
            second.Release.TrySetResult();
        }
    }

    private static async Task<Guid> StartRefreshAsync(HttpClient client)
    {
        using var response = await client.PostAsync(Root + "/refresh", null);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("attemptId").GetGuid();
    }

    private static async Task<JsonElement> AwaitRefreshAsync(HttpClient client, Guid attempt)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (true)
        {
            var status = await client.GetFromJsonAsync<JsonElement>(Root + "/status", deadline.Token);
            var last = status.GetProperty("lastAttempt");
            if (last.ValueKind != JsonValueKind.Null && last.GetProperty("id").GetGuid() == attempt
                && last.GetProperty("status").GetString() is not ("Queued" or "Running"))
            {
                Assert.Equal("Succeeded", last.GetProperty("status").GetString());
                return status;
            }
            await Task.Delay(50, deadline.Token);
        }
    }
}
