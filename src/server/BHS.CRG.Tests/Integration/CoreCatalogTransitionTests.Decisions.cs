using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Application.Documents;
using BHS.CRG.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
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
        await AddRawAsync(units.Id, "Упаковка", aliases: ["уп."]);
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
}
