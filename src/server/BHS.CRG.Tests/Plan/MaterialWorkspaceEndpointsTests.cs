using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Modules.Plan;
using BHS.CRG.Modules.Plan.Data;
using BHS.CRG.Tests.Integration;
using BHS.CRG.Tests.Support;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Plan;

[Collection(PlanOnlyCollection.Name)]
public class MaterialWorkspaceEndpointsTests(PlanOnlyHost host)
{
    private const string InvoiceJustification = "Счёт-фактура №68 от 21.08.2026";

    [Fact]
    public async Task Вхождения_из_двух_источников_страницами_с_целями_и_ценами_под_правом()
    {
        var (estimate, revision, name, first, second) = await SeedAsync();
        await new WorkTypeSeed(host).ArchiveAsync(second);
        var reader = await GrantedSignIn.WithPermissionsAsync(host, PlanModule.EstimateRead);
        var group = await GroupAsync(reader, revision);
        var key = group.GetProperty("key").GetString()!;
        Assert.Contains(group.GetProperty("marks").EnumerateArray(), m => m.GetProperty("code").GetString() == "mixed");
        Assert.Equal(1, group.GetProperty("standaloneOccurrences").GetInt32());
        Assert.Equal(1, group.GetProperty("embeddedOccurrences").GetInt32());
        Assert.Equal(0, group.GetProperty("unmatchedOccurrences").GetInt32());
        Assert.Equal(["01.07.04", InvoiceJustification],
            group.GetProperty("justifications").EnumerateArray().Select(value => value.GetString()));
        Assert.Equal("01.07.04", Assert.Single(group.GetProperty("sourceCodes").EnumerateArray()).GetString());

        var url = OccurrencesUrl(revision, key);
        var page = await reader.GetFromJsonAsync<JsonElement>(url + "&limit=1");
        Assert.Equal(2, page.GetProperty("total").GetInt32());
        Assert.Equal(1, page.GetProperty("nextOffset").GetInt32());
        Assert.Equal(await RateMatchFlow.VersionAsync(reader, estimate, revision), page.GetProperty("version").GetString());
        var embedded = Assert.Single(page.GetProperty("items").EnumerateArray());
        Assert.Equal("embedded", embedded.GetProperty("source").GetString());
        Assert.Equal("12", embedded.GetProperty("rowNumber").GetString());
        Assert.Equal(name, embedded.GetProperty("name").GetString());
        Assert.Equal("01.07.04", embedded.GetProperty("justification").GetString());
        Assert.Equal(first, Target(embedded));
        Assert.False(embedded.TryGetProperty("cost", out _));
        Assert.Equal("cost", Assert.Single(page.GetProperty("hidden").EnumerateArray()).GetProperty("code").GetString());
        Assert.Equal(2, page.GetProperty("targets").GetArrayLength());

        var estimator = await GrantedSignIn.WithPermissionsAsync(host, PlanModule.EstimateRead, PlanModule.EstimateCost);
        var next = await estimator.GetFromJsonAsync<JsonElement>(url + "&offset=1&limit=1");
        var standalone = Assert.Single(next.GetProperty("items").EnumerateArray());
        Assert.Equal("standalone", standalone.GetProperty("source").GetString());
        Assert.Equal("13.1", standalone.GetProperty("rowNumber").GetString());
        Assert.Equal("Материалы", standalone.GetProperty("section").GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, standalone.GetProperty("code").ValueKind);
        Assert.Equal(InvoiceJustification, standalone.GetProperty("justification").GetString());
        Assert.Equal(3m, standalone.GetProperty("quantity").GetDecimal());
        Assert.Equal(second, Target(standalone));
        Assert.True(standalone.GetProperty("target").GetProperty("archived").GetBoolean());
        Assert.Equal(50m, standalone.GetProperty("cost").GetProperty("unitPrice").GetDecimal());
        Assert.Equal(150m, standalone.GetProperty("cost").GetProperty("amount").GetDecimal());
        Assert.NotEqual(embedded.GetProperty("rowId").GetGuid(), standalone.GetProperty("rowId").GetGuid());
        Assert.Equal(JsonValueKind.Null, next.GetProperty("nextOffset").ValueKind);

        var filtered = await reader.GetFromJsonAsync<JsonElement>(url + "&source=standalone");
        Assert.Equal(1, filtered.GetProperty("total").GetInt32());
        Assert.Equal(2, filtered.GetProperty("groupTotal").GetInt32());
        Assert.Equal(2, filtered.GetProperty("targets").GetArrayLength());
        Assert.Equal(standalone.GetProperty("id").GetGuid(), Assert.Single(filtered.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
        Assert.Equal(HttpStatusCode.BadRequest, (await reader.GetAsync(url + "&offset=-1")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await reader.GetAsync(url + "&source=other")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await reader.GetAsync(OccurrencesUrl(Guid.NewGuid(), key))).StatusCode);

        var other = await EstimateSeed.RevisionAsync(host, estimate, Row("Другой материал", 1m, null, false));
        Assert.Equal(HttpStatusCode.NotFound, (await reader.GetAsync(OccurrencesUrl(other.Id, key))).StatusCode);
        var older = await reader.GetFromJsonAsync<JsonElement>(url);
        Assert.Equal(2, older.GetProperty("items").GetArrayLength());
        var noAccess = await GrantedSignIn.WithPermissionsAsync(host, PlanModule.EstimateCost);
        Assert.Equal(HttpStatusCode.Forbidden, (await noAccess.GetAsync(url)).StatusCode);
    }

    [Fact]
    public async Task Предпросмотр_держит_один_снимок_если_карточку_заменили_между_запросами()
    {
        var (estimate, revision, name, first, second) = await SeedAsync();
        using var editor = await EstimateImportFlow.EditorAsync(host);
        var key = (await GroupAsync(editor, revision)).GetProperty("key").GetString()!;
        var version = await RateMatchFlow.VersionAsync(editor, estimate, revision);
        var chosen = await new ResourceMatchingTests(host).NomenclatureAsync("Новая карточка для " + name);
        var race = new AssignAfterGroupRead(async ct =>
        {
            using var response = await editor.SendAsync(GroupMatch(revision, version,
                new { key, nomenclatureId = chosen, onlyUnmatched = false, remember = false }), ct);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(ct));
        });
        await using var probed = host.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddDbContext<PlanDbContext>(options => options.AddInterceptors(race))));
        using var reader = probed.CreateClient();
        reader.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;

        var url = OccurrencesUrl(revision, key);
        var snapshot = await reader.GetFromJsonAsync<JsonElement>(url + "&limit=1");
        Assert.True(race.Fired, "Запись должна произойти между чтением группы и чтением страницы.");
        Assert.Equal(version, snapshot.GetProperty("version").GetString());
        var item = Assert.Single(snapshot.GetProperty("items").EnumerateArray());
        Assert.Equal(first, Target(item));
        Assert.False(item.GetProperty("target").GetProperty("missing").GetBoolean());
        Assert.Equal([first, second], snapshot.GetProperty("targets").EnumerateArray().Select(Target));

        var current = await editor.GetFromJsonAsync<JsonElement>(url);
        Assert.NotEqual(version, current.GetProperty("version").GetString());
        Assert.All(current.GetProperty("items").EnumerateArray(), occurrence => Assert.Equal(chosen, Target(occurrence)));
    }

    private sealed class AssignAfterGroupRead(Func<CancellationToken, Task> assign) : DbCommandInterceptor
    {
        public bool Fired { get; private set; }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result,
            CancellationToken ct = default)
        {
            if (!Fired && command.CommandText.Contains("FROM plan.estimate_row_materials", StringComparison.Ordinal)
                && command.CommandText.Contains("source_name", StringComparison.Ordinal))
            {
                Fired = true;
                await assign(ct);
            }
            return result;
        }
    }

    [Fact]
    public async Task Правка_вхождения_и_группы_сохраняет_количество_и_уважает_память_и_фиксацию()
    {
        var (_, revision, name, first, second) = await SeedAsync();
        var editor = await EstimateImportFlow.EditorAsync(host);
        var key = (await GroupAsync(editor, revision)).GetProperty("key").GetString()!;
        var url = OccurrencesUrl(revision, key);
        var original = await editor.GetFromJsonAsync<JsonElement>(url);
        var seen = original.GetProperty("version").GetString()!;
        var originalItems = original.GetProperty("items").EnumerateArray().ToArray();
        var embeddedId = originalItems[0].GetProperty("id").GetGuid();
        var third = await new ResourceMatchingTests(host).NomenclatureAsync("Новая карточка для " + name);

        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PlanDbContext>();
        var memoryKey = ResourceMatchKey.Of(name, "м")!;
        db.ResourceMatches.Add(ResourceMatch.Create(memoryKey, first, null, null));
        await db.SaveChangesAsync();

        using var single = await editor.SendAsync(ResourceMatchingTests.Match(revision, embeddedId, seen,
            new { nomenclatureId = third, remember = false }));
        Assert.True(single.IsSuccessStatusCode, await single.Content.ReadAsStringAsync());
        var afterSingle = await editor.GetFromJsonAsync<JsonElement>(url);
        var items = afterSingle.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal([third, second], items.Select(Target));
        Assert.Equal([2m, 3m], items.Select(item => item.GetProperty("quantity").GetDecimal()));
        Assert.Equal(first, await RememberedAsync());

        var body = new { key, nomenclatureId = third, onlyUnmatched = false, remember = true };
        Assert.Equal(HttpStatusCode.Conflict, (await editor.SendAsync(GroupMatch(revision, seen, body))).StatusCode);
        var version = afterSingle.GetProperty("version").GetString()!;
        using var group = await editor.SendAsync(GroupMatch(revision, version, body));
        Assert.True(group.IsSuccessStatusCode, await group.Content.ReadAsStringAsync());
        Assert.Equal(1, (await group.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("matched").GetInt32());
        var afterGroup = await editor.GetFromJsonAsync<JsonElement>(url);
        Assert.All(afterGroup.GetProperty("items").EnumerateArray(), item => Assert.Equal(third, Target(item)));
        Assert.Equal([2m, 3m], afterGroup.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("quantity").GetDecimal()));
        Assert.Equal(third, await RememberedAsync());

        await new WorkTypeSeed(host).ArchiveAsync(first);
        Assert.Equal(HttpStatusCode.BadRequest, (await editor.SendAsync(GroupMatch(revision,
            afterGroup.GetProperty("version").GetString(), new { key, nomenclatureId = first, remember = false }))).StatusCode);

        var entity = await db.EstimateRevisions.SingleAsync(r => r.Id == revision);
        entity.Freeze(new EstimateFreeze("schedule", "График электромонтажа"), DateTimeOffset.UtcNow);
        await db.SaveChangesAsync();
        var frozen = await editor.GetFromJsonAsync<JsonElement>(url);
        Assert.True(frozen.GetProperty("frozen").GetBoolean());
        var frozenVersion = frozen.GetProperty("version").GetString();
        Assert.Equal(HttpStatusCode.Conflict, (await editor.SendAsync(GroupMatch(revision, frozenVersion,
            new { key, nomenclatureId = second, onlyUnmatched = false, remember = false }))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await editor.SendAsync(ResourceMatchingTests.Match(revision, embeddedId, frozenVersion,
            new { nomenclatureId = second, remember = false }))).StatusCode);
        var still = await editor.GetFromJsonAsync<JsonElement>(url);
        Assert.All(still.GetProperty("items").EnumerateArray(), item => Assert.Equal(third, Target(item)));

        Task<Guid> RememberedAsync() => db.ResourceMatches.AsNoTracking().Where(m => m.KeyHash == memoryKey.Hash)
            .Select(m => m.NomenclatureId).SingleAsync();
    }

    private async Task<(Guid Estimate, Guid Revision, string Name, Guid First, Guid Second)> SeedAsync()
    {
        var site = await EstimateSeed.SiteAsync(host);
        var estimate = await EstimateSeed.EstimateAsync(host, site.Construction);
        var name = "Кабель " + Guid.NewGuid().ToString("N");
        var seed = new ResourceMatchingTests(host);
        var first = await seed.NomenclatureAsync(name);
        var second = await seed.NomenclatureAsync(name + " бухта");
        var revision = await EstimateSeed.RevisionAsync(host, estimate, Row(name, 2m, first, false), Row(name, 3m, second, true));
        return (estimate, revision.Id, name, first, second);
    }

    private static EstimateRowDraft Row(string name, decimal amount, Guid? target, bool standalone) => new(
        standalone ? name : "Прокладка кабеля",
        LsrSectionCode: standalone ? "2" : "1", LsrSectionName: standalone ? "Материалы" : "Монтаж",
        RateCode: standalone ? InvoiceJustification : "ГЭСНм08-02-399-01",
        Number: standalone ? "13.1" : "12", Kind: standalone ? EstimateRowKind.Material : EstimateRowKind.Work,
        Materials: [new(name, amount, standalone ? null : "01.07.04", "м",
            NomenclatureId: target, UnitPrice: 50m, Amount: amount * 50m)]);

    private static async Task<JsonElement> GroupAsync(HttpClient client, Guid revision) =>
        Assert.Single((await client.GetFromJsonAsync<JsonElement>($"/api/plan/revisions/{revision}/materials"))
            .GetProperty("items").EnumerateArray());

    private static Guid Target(JsonElement item) => item.GetProperty("target").GetProperty("id").GetGuid();

    private static string OccurrencesUrl(Guid revision, string key) =>
        $"/api/plan/revisions/{revision}/materials/occurrences?key={Uri.EscapeDataString(key)}";

    private static HttpRequestMessage GroupMatch(Guid revision, string? version, object body) =>
        RateMatchFlow.With(HttpMethod.Put, $"/api/plan/revisions/{revision}/materials/match", version, body);
}
