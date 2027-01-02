using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Application.Documents;
using BHS.CRG.Domain.Objects;
using BHS.CRG.Domain.Settings;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Tests.Support;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public sealed partial class CoreCatalogTransitionTests
{
    [Fact]
    public async Task SavesDraftDecisionsWithoutChangingCatalogAndReplaysAcceptedCommand()
    {
        var units = await seed.TypeAsync(CoreRecordTypes.UnitCode, "Единицы");
        var piece = await AddRawAsync(units.Id, "Штука", aliases: ["шт.", "шт"]);
        var pack = await AddRawAsync(units.Id, "уп.");
        var otherPack = await AddRawAsync(units.Id, "Упаковка", aliases: ["уп."]);
        var root = await seed.TypeAsync(CoreRecordTypes.WorkTypeCode, "Виды работ", UnitSchema);
        var first = await AddRawAsync(root.Id, "Первая", Data("шт."));
        var second = await AddRawAsync(root.Id, "Вторая", Data("шт."));
        var third = await AddRawAsync(root.Id, "Третья", Data("шт"));
        var ambiguous = await AddRawAsync(root.Id, "Спорная", Data("уп."));
        await seed.ArchiveAsync(ambiguous.Id);
        var missing = await AddRawAsync(root.Id, "Без единицы", Data(Missing));
        var before = await StoredAsync(root.Id);
        using var editor = await SignedInAsync(CorePermissions.WorkTypesEdit, CorePermissions.UnitsEdit);
        var initial = (await editor.GetFromJsonAsync<CoreCatalogTransition>(WorkUrl))!;
        using var ok = await SaveDecision(editor, initial.Version, Guid.NewGuid(), ("уп.", pack.Id));
        ok.EnsureSuccessStatusCode();
        var manual = (await editor.GetFromJsonAsync<CoreCatalogTransition>(WorkUrl))!;
        Assert.Equal(new TransitionDecision(ambiguous.Id, UnitField, "уп.", pack.Id), Assert.Single(manual.Decisions));

        var bulkId = Guid.NewGuid();
        var identical = await Task.WhenAll(
            SaveDecision(editor, manual.Version, bulkId, ("шт.", piece.Id), ("шт", piece.Id)),
            SaveDecision(editor, manual.Version, bulkId, ("шт.", piece.Id), ("шт", piece.Id)));
        using var bulk = identical[0];
        using var concurrentRetry = identical[1];
        bulk.EnsureSuccessStatusCode();
        concurrentRetry.EnsureSuccessStatusCode();
        var receipt = await bulk.Content.ReadAsStringAsync();
        Assert.Equal(receipt, await concurrentRetry.Content.ReadAsStringAsync());
        var afterBulk = (await editor.GetFromJsonAsync<CoreCatalogTransition>(WorkUrl))!;
        Assert.Equal(4, afterBulk.Decisions.Count);

        using var intent = await SaveDecision(editor, afterBulk.Version, Guid.NewGuid(), (Missing, null));
        intent.EnsureSuccessStatusCode();
        var afterIntent = (await editor.GetFromJsonAsync<CoreCatalogTransition>(WorkUrl))!;
        Assert.Equal(new TransitionDecision(missing.Id, UnitField, Missing, null),
            Assert.Single(afterIntent.Decisions, decision => decision.UnitId is null));
        Assert.Equal(before, await StoredAsync(root.Id));
        using var retry = await SaveDecision(editor, manual.Version, bulkId, ("шт.", piece.Id), ("шт", piece.Id));
        retry.EnsureSuccessStatusCode();
        Assert.Equal(receipt, await retry.Content.ReadAsStringAsync());
        using var different = await SaveDecision(editor, manual.Version, bulkId, ("шт.", piece.Id));
        Assert.Equal(HttpStatusCode.Conflict, different.StatusCode);
        using var other = await SignedInAsync(CorePermissions.WorkTypesEdit, CorePermissions.UnitsEdit);
        Assert.Empty((await other.GetFromJsonAsync<CoreCatalogTransition>(WorkUrl))!.Decisions);

        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var changed = await db.DomainObjects.SingleAsync(row => row.Id == first.Id);
        changed.SetData(JsonDocument.Parse(Data("уп.")));
        await db.SaveChangesAsync();
        var added = await AddRawAsync(root.Id, "Новая", Data("шт."));
        using var staleCatalog = await SaveDecision(editor, afterIntent.Version, Guid.NewGuid(), ("шт.", piece.Id));
        Assert.Equal(HttpStatusCode.Conflict, staleCatalog.StatusCode);
        var refreshed = (await editor.GetFromJsonAsync<CoreCatalogTransition>(WorkUrl))!;
        Assert.Equal(new[] { second.Id, third.Id, ambiguous.Id, missing.Id }.Order(),
            refreshed.Decisions.Select(decision => decision.CardId).Order());
        Assert.Contains(refreshed.Groups.SelectMany(group => group.Cards), card => card.Id == added.Id);

        using var partial = await SaveDecision(editor, refreshed.Version, Guid.NewGuid(), ("уп.", otherPack.Id));
        partial.EnsureSuccessStatusCode();
        var resolved = (await editor.GetFromJsonAsync<CoreCatalogTransition>(WorkUrl))!;
        Assert.Equal(pack.Id, Assert.Single(resolved.Decisions, decision => decision.CardId == ambiguous.Id).UnitId);
        Assert.Equal(otherPack.Id, Assert.Single(resolved.Decisions, decision => decision.CardId == first.Id).UnitId);

        using var remainingUnique = await SaveDecision(editor, resolved.Version, Guid.NewGuid(), ("шт.", piece.Id));
        remainingUnique.EnsureSuccessStatusCode();
        var result = await remainingUnique.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, result.GetProperty("count").GetInt32());
        var after = (await editor.GetFromJsonAsync<CoreCatalogTransition>(WorkUrl))!;
        Assert.Equal(new[] { added.Id, second.Id }.Order(), after.Decisions
            .Where(decision => decision.Value == "шт." && decision.UnitId == piece.Id)
            .Select(decision => decision.CardId).Order());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KeepsDecisionAfterUnchangedPutButRejectsStaleTokenAndRechecksChangedContent(bool updateUnit)
    {
        var units = await seed.TypeAsync(CoreRecordTypes.UnitCode, "Единицы");
        var unit = await AddRawAsync(units.Id, "Штука", aliases: ["шт."]);
        var root = await seed.TypeAsync(CoreRecordTypes.WorkTypeCode, "Виды работ", UnitSchema);
        var card = await AddRawAsync(root.Id, "Работа", Data("шт."));
        using var editor = await SignedInAsync(CorePermissions.WorkTypesEdit, CorePermissions.CatalogEdit, CorePermissions.UnitsEdit);
        var proposal = (await editor.GetFromJsonAsync<CoreCatalogTransition>(WorkUrl))!;
        using var saved = await SaveDecision(editor, proposal.Version, Guid.NewGuid(), ("шт.", unit.Id));
        saved.EnsureSuccessStatusCode();
        var before = (await editor.GetFromJsonAsync<CoreCatalogTransition>(WorkUrl))!;
        var decision = new TransitionDecision(card.Id, UnitField, "шт.", unit.Id);
        Assert.Equal(decision, Assert.Single(before.Decisions));

        var target = updateUnit ? unit : card;
        var url = updateUnit ? $"/api/common-data/{target.Id}" : $"/api/work-types/{target.Id}";
        using var unchanged = await PutDecisionInput(editor, url, target, target.DisplayName, target.Version);
        unchanged.EnsureSuccessStatusCode();
        var after = (await editor.GetFromJsonAsync<CoreCatalogTransition>(WorkUrl))!;
        Assert.NotEqual(before.Version, after.Version);
        using var stale = await SaveDecision(editor, before.Version, Guid.NewGuid(), ("шт.", unit.Id));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal(decision, Assert.Single(after.Decisions));

        var group = Assert.Single(after.Groups);
        var current = updateUnit ? Assert.Single(group.Candidates).Version : Assert.Single(group.Cards).Version;
        using var changed = await PutDecisionInput(editor, url, target, "Уточнённое название", current);
        changed.EnsureSuccessStatusCode();
        var refreshed = (await editor.GetFromJsonAsync<CoreCatalogTransition>(WorkUrl))!;
        Assert.Empty(refreshed.Decisions);
    }

    [Theory]
    [InlineData(false, "1.0", "1", "2")]
    [InlineData(true, "1.0", "1", "2")]
    [InlineData(false, "-0.000", "0", "0.0001")]
    [InlineData(true, "9007199254740993.0", "9007199254740993", "9007199254740992")]
    public async Task EquivalentNumbersInPutPreserveDecisionButKeepVersionCheck(bool updateUnit,
        string original, string equivalent, string different)
    {
        var units = await seed.TypeAsync(CoreRecordTypes.UnitCode, "Единицы",
            """{"fields":[{"key":"Множитель","type":"number"}]}""");
        var unit = await AddRawAsync(units.Id, "Штука", $"{{\"Множитель\":{original}}}", aliases: ["шт."]);
        var root = await seed.TypeAsync(CoreRecordTypes.WorkTypeCode, "Виды работ",
            """{"fields":[{"key":"Единица","type":"string"},{"key":"Множитель","type":"number"}]}""");
        var card = await AddRawAsync(root.Id, "Вид работы", $"{{\"Единица\":\"шт.\",\"Множитель\":{original}}}");
        using var editor = await SignedInAsync(CorePermissions.WorkTypesEdit, CorePermissions.CatalogEdit, CorePermissions.UnitsEdit);
        var proposal = (await editor.GetFromJsonAsync<CoreCatalogTransition>(WorkUrl))!;
        using var saved = await SaveDecision(editor, proposal.Version, Guid.NewGuid(), ("шт.", unit.Id));
        saved.EnsureSuccessStatusCode();
        var before = (await editor.GetFromJsonAsync<CoreCatalogTransition>(WorkUrl))!;
        var decision = Assert.Single(before.Decisions);

        var target = updateUnit ? unit : card;
        var url = updateUnit ? $"/api/common-data/{target.Id}" : $"/api/work-types/{target.Id}";
        var json = target.Data.RootElement.GetRawText();
        using var unchanged = await PutDecisionInput(editor, url, target, target.DisplayName, target.Version,
            json.Replace(original, equivalent, StringComparison.Ordinal));
        unchanged.EnsureSuccessStatusCode();
        var after = (await editor.GetFromJsonAsync<CoreCatalogTransition>(WorkUrl))!;
        Assert.NotEqual(before.Version, after.Version);
        Assert.Equal(decision, Assert.Single(after.Decisions));
        using var stale = await SaveDecision(editor, before.Version, Guid.NewGuid(), ("шт.", unit.Id));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

        var group = Assert.Single(after.Groups);
        var version = updateUnit ? Assert.Single(group.Candidates).Version : Assert.Single(group.Cards).Version;
        using var changed = await PutDecisionInput(editor, url, target, target.DisplayName, version,
            json.Replace(original, different, StringComparison.Ordinal));
        changed.EnsureSuccessStatusCode();
        Assert.Empty((await editor.GetFromJsonAsync<CoreCatalogTransition>(WorkUrl))!.Decisions);
    }

    [Fact]
    public async Task ParallelFirstSavesWriteDraftBeforeReceiptAndReturnIdenticalResponse()
    {
        var units = await seed.TypeAsync(CoreRecordTypes.UnitCode, "Единицы");
        var unit = await AddRawAsync(units.Id, "Штука", aliases: ["шт."]);
        var root = await seed.TypeAsync(CoreRecordTypes.WorkTypeCode, "Виды работ", UnitSchema);
        var card = await AddRawAsync(root.Id, "Вид работы", Data("шт."));
        var gate = new FirstDraftWrites();
        await using var host = fixture.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<AppDbContext>(options => options.AddInterceptors(gate))));
        using var editor = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.TypesEdit,
            CorePermissions.CatalogRead, CorePermissions.WorkTypesEdit, CorePermissions.UnitsEdit);
        var proposal = (await editor.GetFromJsonAsync<CoreCatalogTransition>(WorkUrl))!;
        var command = Guid.NewGuid();
        var replies = await Task.WhenAll(SaveDecision(editor, proposal.Version, command, ("шт.", unit.Id)),
            SaveDecision(editor, proposal.Version, command, ("шт.", unit.Id)));
        using var first = replies[0];
        using var second = replies[1];
        first.EnsureSuccessStatusCode();
        second.EnsureSuccessStatusCode();
        Assert.Equal(await first.Content.ReadAsStringAsync(), await second.Content.ReadAsStringAsync());
        var after = (await editor.GetFromJsonAsync<CoreCatalogTransition>(WorkUrl))!;
        Assert.Equal(new TransitionDecision(card.Id, UnitField, "шт.", unit.Id), Assert.Single(after.Decisions));
    }

    private sealed class FirstDraftWrites : SaveChangesInterceptor
    {
        private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int arrivals;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context is not { } db) return result;
            var added = db.ChangeTracker.Entries<ServiceStateEntity>().Where(entry => entry.State == EntityState.Added)
                .Select(entry => entry.Entity.Key).ToArray();
            if (!added.Any(key => key.StartsWith("unf02:draft:", StringComparison.Ordinal))) return result;

            Assert.Single(added);
            if (Interlocked.Increment(ref arrivals) == 2) ready.SetResult();
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            return result;
        }
    }

    [Fact]
    public async Task DecisionWritesRequireCurrentVersionAndBothSubjectAndUnitRights()
    {
        var units = await seed.TypeAsync(CoreRecordTypes.UnitCode, "Единицы");
        var unit = await AddRawAsync(units.Id, "Штука", aliases: ["шт."]);
        var root = await seed.TypeAsync(CoreRecordTypes.WorkTypeCode, "Виды работ", UnitSchema);
        await AddRawAsync(root.Id, "Вид работы", Data("шт."));
        var before = await StoredAsync(root.Id);
        using var editor = await SignedInAsync(CorePermissions.WorkTypesEdit, CorePermissions.UnitsEdit);
        using var withoutUnits = await SignedInAsync(CorePermissions.WorkTypesEdit);
        using var otherSubject = await SignedInAsync(CorePermissions.CatalogEdit, CorePermissions.UnitsEdit);
        using var anonymous = fixture.CreateClient();
        var proposal = (await editor.GetFromJsonAsync<CoreCatalogTransition>(WorkUrl))!;
        var operationId = Guid.NewGuid();
        foreach (var (client, version, expected) in new[] {
            (anonymous, (string?)null, HttpStatusCode.Unauthorized),
            (withoutUnits, (string?)null, HttpStatusCode.Forbidden),
            (otherSubject, proposal.Version, HttpStatusCode.Forbidden),
            (editor, (string?)null, HttpStatusCode.BadRequest),
            (editor, "*", HttpStatusCode.BadRequest),
            (editor, new string('a', 64), HttpStatusCode.Conflict),
        })
        {
            using var response = await SaveDecision(client, version, operationId, ("шт.", unit.Id));
            Assert.Equal(expected, response.StatusCode);
        }
        using var illegalTarget = await SaveDecision(editor, proposal.Version, operationId, ("шт.", Guid.NewGuid()));
        Assert.Equal(HttpStatusCode.BadRequest, illegalTarget.StatusCode);
        using var mixed = await SaveDecision(editor, proposal.Version, operationId, ("шт.", unit.Id), ("неизвестная", null));
        Assert.Equal(HttpStatusCode.BadRequest, mixed.StatusCode);
        Assert.Empty((await editor.GetFromJsonAsync<CoreCatalogTransition>(WorkUrl))!.Decisions);
        using var accepted = await SaveDecision(editor, $"\"{proposal.Version}\"", operationId, ("шт.", unit.Id));
        accepted.EnsureSuccessStatusCode();
        using var stale = await SaveDecision(editor, proposal.Version, Guid.NewGuid(), ("шт.", unit.Id));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal(before, await StoredAsync(root.Id));
    }

    private static async Task<HttpResponseMessage> SaveDecision(HttpClient client, string? version, Guid operationId,
        params (string Value, Guid? UnitId)[] decisions)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, WorkUrl + "/decisions")
        {
            Content = JsonContent.Create(new { operationId, decisions = decisions.Select(item => new { item.Value, item.UnitId }) }),
        };
        if (version is not null) request.Headers.TryAddWithoutValidation("If-Match", version);
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> PutDecisionInput(HttpClient client, string url, DomainObject row,
        string? displayName, string version, string? data = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, url)
        {
            Content = JsonContent.Create(new { displayName, data = data ?? row.Data.RootElement.GetRawText(), aliases = row.Aliases }),
        };
        request.Headers.TryAddWithoutValidation("If-Match", version);
        return await client.SendAsync(request);
    }
}
