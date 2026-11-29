using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Api.Modules.Ports;
using BHS.CRG.Application.DataSets;
using BHS.CRG.Application.DataSnapshots;
using BHS.CRG.Domain.DataSets;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Modules.Plan;
using BHS.CRG.Modules.Plan.Data;
using BHS.CRG.Modules.Ports;
using BHS.CRG.Tests.Integration;
using BHS.CRG.Tests.Support;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NPOI.SS.UserModel;
using NPOI.XSSF.UserModel;
using static BHS.CRG.Tests.Plan.OfferDerivativeScenario;

namespace BHS.CRG.Tests.Plan;

public partial class PlanTablesTests
{
    private const string EstimateAddress = "/api/tables/plan.estimate-rows";
    private const string CustomCost = "ДополнительнаяСумма";
    private const string EstimateRowName = "НаименованиеСтроки";
    private static readonly string[] ProtectedEstimateColumns = ["СтоимостьЕдиницы", "Итого", CustomCost, "Шифр"];

    [Fact]
    public async Task Подписи_позиций_читаются_для_страницы_отобранной_сметы()
    {
        var site = await EstimateSeed.SiteAsync(host);
        var estimate = await EstimateSeed.EstimateAsync(host, site.Construction);
        var first = await EstimateSeed.MatchedRowAsync(host, site, 100m, "Первая строка");
        var classifier = await EstimateSeed.ClassifierAsync(host);
        using var scope = host.Services.CreateScope();
        var items = scope.ServiceProvider.GetRequiredService<IModulePlanItems>();
        var wholeSite = await items.FindOrCreateAsync(new(classifier.WorkType, site.Construction, null, classifier.Unit));
        await EstimateSeed.RevisionAsync(host, estimate, first,
            first with { Name = "Вторая строка", PlanItemId = wholeSite.Item!.Id });
        var otherSite = await EstimateSeed.SiteAsync(host);
        var otherEstimate = await EstimateSeed.EstimateAsync(host, otherSite.Construction);
        await EstimateSeed.RevisionAsync(host, otherEstimate, await EstimateSeed.MatchedRowAsync(host, otherSite, 100m));

        var requested = new List<Guid>();
        using var factory = host.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddScoped<ModulePlanItemsPort>();
            services.AddScoped<IModulePlanItems>(provider => new TracedPlanItems(
                provider.GetRequiredService<ModulePlanItemsPort>(), requested));
        }));
        using var reader = await GrantedSignIn.WithPermissionsAsync(factory, PlanModule.EstimateRead);
        var filter = Condition("КлючСметы", "eq", estimate.ToString());
        var table = await ReadAsync(reader.GetAsync($"{EstimateAddress}?filter={filter}&limit=1"));
        var row = Assert.Single(table.GetProperty("rows").EnumerateArray());
        Assert.Equal(2, table.GetProperty("count").GetInt32());
        Assert.Equal("Первая строка", row.GetProperty(EstimateRowName).GetString());
        Assert.Contains("ЭОМ-1", row.GetProperty("ПозицияПеречня").GetString());
        Assert.Equal(first.PlanItemId!.Value, Assert.Single(requested));

        var byPosition = Uri.EscapeDataString(JsonSerializer.Serialize(new
        {
            type = "group", logic = "and",
            children = new[] { Clause("КлючСметы", "eq", estimate.ToString()), Clause("ПозицияПеречня", "contains", "Стройка в целом") },
        }));
        var filtered = await ReadAsync(reader.GetAsync($"{EstimateAddress}?filter={byPosition}&limit=1"));
        var selected = Assert.Single(filtered.GetProperty("rows").EnumerateArray());
        Assert.Equal("Вторая строка", selected.GetProperty(EstimateRowName).GetString());

        var sorted = await ReadAsync(reader.GetAsync(
            $"{EstimateAddress}?filter={filter}&sort=ПозицияПеречня&totals=ПозицияПеречня&limit=1"));
        Assert.Equal("Вторая строка", Assert.Single(sorted.GetProperty("rows").EnumerateArray())
            .GetProperty(EstimateRowName).GetString());
        Assert.Equal(2, sorted.GetProperty("totals").GetProperty("ПозицияПеречня").GetProperty("count").GetInt32());
    }

    private sealed class TracedPlanItems(IModulePlanItems inner, List<Guid> requested) : IModulePlanItems
    {
        public Task<PlanItemOutcome> FindOrCreateAsync(PlanItemKey key, CancellationToken ct) =>
            inner.FindOrCreateAsync(key, ct);

        public Task<PlanItemBatch> FindOrCreateManyAsync(IReadOnlyCollection<PlanItemKey> keys, CancellationToken ct) =>
            inner.FindOrCreateManyAsync(keys, ct);

        public Task<IReadOnlyList<ModulePlanItem>> GetAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
        {
            requested.AddRange(ids);
            return inner.GetAsync(ids, ct);
        }

        public Task<IReadOnlyList<ModulePlanItem>> ForSitesAsync(IReadOnlyCollection<Guid> siteIds, CancellationToken ct) =>
            inner.ForSitesAsync(siteIds, ct);
    }

    [Fact]
    public async Task Строки_сметы_читаются_по_действующей_редакции_с_текущими_частями()
    {
        var site = await EstimateSeed.SiteAsync(host);
        var estimate = await EstimateSeed.EstimateAsync(host, site.Construction);
        var first = await EstimateSeed.RevisionAsync(host, estimate, new EstimateRowDraft("Прежняя строка"));
        var matched = await EstimateSeed.MatchedRowAsync(host, site, 1200m);
        var second = await EstimateSeed.RevisionAsync(host, estimate,
            matched with { Name = "Сопоставленная работа", LsrSectionName = "Кабельные сети" },
            new EstimateRowDraft("Несопоставленная работа"),
            new EstimateRowDraft("Строка-материал", Kind: EstimateRowKind.Material));
        var matchedId = (await DistributionFlow.RowIdsAsync(host, second.Id))[0];
        using var editor = await DistributionFlow.EditorAsync(host);
        await DistributionFlow.LinesAsync(editor, second.Id,
            DistributionFlow.Line(matchedId, "plan", (site.Section, 700m)));

        using var reader = await GrantedSignIn.WithPermissionsAsync(host, PlanModule.EstimateRead);
        var filter = Condition("КлючСметы", "eq", estimate.ToString());
        var before = await ReadAsync(reader.GetAsync($"{EstimateAddress}?filter={filter}"));
        Assert.Equal("Прежняя строка", Assert.Single(before.GetProperty("rows").EnumerateArray()).GetProperty(EstimateRowName).GetString());
        var firstRowId = (await DistributionFlow.RowIdsAsync(host, first.Id))[0];
        var version = Version(await ReadAsync(editor.GetAsync($"/api/plan/estimates/{estimate}")));
        await ReadAsync(SendAsync(editor, HttpMethod.Post, $"/api/plan/estimates/{estimate}/current-revision",
            version, new { revisionId = second.Id }));

        var table = await ReadAsync(reader.GetAsync($"{EstimateAddress}?filter={filter}&totals=Распределено"));
        var rows = table.GetProperty("rows").EnumerateArray().ToList();
        Assert.Equal(3, rows.Count);
        Assert.All(rows, row => Assert.Equal(2m, row.GetProperty("Редакция").GetDecimal()));
        Assert.DoesNotContain(table.GetProperty("keys").EnumerateArray(), id => id.GetString() == firstRowId.ToString());
        Assert.Equal("Кабельные сети", rows[0].GetProperty("РазделЛСР").GetString());
        Assert.Equal(12m, rows[0].GetProperty("Объём").GetDecimal());
        Assert.Equal(7m, rows[0].GetProperty("Распределено").GetDecimal());
        Assert.Equal("Да", rows[0].GetProperty("Сопоставлено").GetString());
        Assert.NotNull(rows[0].GetProperty("ПозицияПеречня").GetString());
        Assert.Equal("Нет вида работы и позиции перечня", rows[1].GetProperty("Сопоставлено").GetString());
        Assert.Equal("Материал", rows[2].GetProperty("Сопоставлено").GetString());
        Assert.Equal(7m, table.GetProperty("totals").GetProperty("Распределено").GetProperty("sum").GetDecimal());
        Assert.Equal("Строки действующих редакций смет всех строек; стоимость — по праву на себестоимость",
            table.GetProperty("boundary").GetString());
    }

    [Fact]
    public async Task Себестоимость_и_поля_схемы_защищены_в_запросах_XLSX_и_опубликованном_источнике()
    {
        var scene = await EstimateSeed.SiteAsync(host);
        var estimate = await EstimateSeed.EstimateAsync(host, scene.Construction);
        using var scope = host.Services.CreateScope();
        var core = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var type = await core.DocumentTypes.SingleAsync(t => t.Code == PlanRecordTypes.EstimateRowCode);
        using var previous = JsonDocument.Parse(type.Schema.RootElement.GetRawText());
        type.UpdateSchema(JsonDocument.Parse("""
            {"fields":[{"key":"ДополнительнаяСумма","type":"number"},{"key":"Шифр","type":"text"}]}
            """));
        await core.SaveChangesAsync();
        try
        {
            await EstimateSeed.RevisionAsync(host, estimate, new EstimateRowDraft("Проверочная строка",
                RateCode: "Защищённый шифр", SourceVolume: 5m, SourceUnit: "шт", UnitCost: 18713m, Total: 93565m,
                Data: """{"ДополнительнаяСумма":61743,"Шифр":"содержимое поля заказчика"}"""));
            var filter = Clause("КлючСметы", "eq", estimate.ToString());
            var filterJson = JsonSerializer.Serialize(filter);
            using var reader = await GrantedSignIn.WithPermissionsAsync(host, PlanModule.EstimateRead, CorePermissions.DataSetsRead);
            using var open = await GrantedSignIn.WithPermissionsAsync(host,
                PlanModule.EstimateRead, PlanModule.EstimateCost, CorePermissions.DataSetsRead, CorePermissions.DataSetsEdit);
            using var denied = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.DataSetsRead);
            Assert.Equal(HttpStatusCode.Forbidden, (await denied.GetAsync(EstimateAddress)).StatusCode);

            var hidden = await ReadAsync(reader.PostAsJsonAsync($"{EstimateAddress}/query",
                new { filter = filterJson, totals = ProtectedEstimateColumns.Append("Объём") }));
            var restrictedRow = Assert.Single(hidden.GetProperty("rows").EnumerateArray());
            Assert.Equal("Проверочная строка", restrictedRow.GetProperty(EstimateRowName).GetString());
            foreach (var key in ProtectedEstimateColumns)
            {
                var column = Assert.Single(hidden.GetProperty("columns").EnumerateArray(), c => c.GetProperty("key").GetString() == key);
                Assert.Equal("no-right", column.GetProperty("unavailable").GetString());
                Assert.Equal(PlanModule.EstimateCost, column.GetProperty("requires").GetString());
                Assert.False(restrictedRow.TryGetProperty(key, out _));
                Assert.False(hidden.GetProperty("totals").TryGetProperty(key, out _));
            }
            AssertNoEstimateCosts(hidden.GetRawText());
            Assert.Equal(HttpStatusCode.Forbidden, (await reader.GetAsync($"{EstimateAddress}?filter={Condition(CustomCost, "gt", "1")}")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await reader.GetAsync($"{EstimateAddress}?sort={CustomCost}:desc")).StatusCode);

            var precise = JsonSerializer.Serialize(new
            {
                type = "group", logic = "and", children = new[] { filter, Clause(CustomCost, "gt", "60000") },
            });
            var visible = await ReadAsync(open.GetAsync($"{EstimateAddress}?filter={Uri.EscapeDataString(precise)}&sort={CustomCost}:desc&totals={CustomCost}"));
            var visibleRow = Assert.Single(visible.GetProperty("rows").EnumerateArray());
            Assert.Equal(61743m, visibleRow.GetProperty(CustomCost).GetDecimal());
            Assert.Equal(93565m, visibleRow.GetProperty("Итого").GetDecimal());
            Assert.Equal("Защищённый шифр", visibleRow.GetProperty("Шифр").GetString());
            Assert.Equal(61743m, visible.GetProperty("totals").GetProperty(CustomCost).GetProperty("sum").GetDecimal());
            await CheckEstimateExportsAsync(reader, open, filterJson);
            var source = await ReadAsync(open.PostAsJsonAsync($"{EstimateAddress}/dataset",
                new { name = "Проверка доступа Plan-28", filter = filterJson }));
            var sourceId = source.GetProperty("sourceId").GetGuid();
            await CheckEstimateSourceAsync(scope.ServiceProvider, sourceId);
            var narrowMcp = await ReadMcpAsync(reader, "get_rows", sourceId);
            AssertNoEstimateCosts(narrowMcp.GetRawText());
            Assert.Equal("Проверочная строка", Assert.Single(narrowMcp.GetProperty("rows").EnumerateArray())
                .GetProperty(EstimateRowName).GetString());
            var fullMcp = await ReadMcpAsync(open, "get_rows", sourceId);
            Assert.Equal("61743", Assert.Single(fullMcp.GetProperty("rows").EnumerateArray()).GetProperty(CustomCost).GetString());
        }
        finally
        {
            type.UpdateSchema(JsonDocument.Parse(previous.RootElement.GetRawText()));
            await core.SaveChangesAsync();
        }
    }

    private static async Task CheckEstimateExportsAsync(HttpClient reader, HttpClient open, string filter)
    {
        async Task<ICell[]> ExportAsync(HttpClient client)
        {
            using var response = await client.PostAsJsonAsync($"{EstimateAddress}/export", new
            {
                filter, columns = ProtectedEstimateColumns.Prepend(EstimateRowName).ToArray(),
            });
            response.EnsureSuccessStatusCode();
            using var book = new XSSFWorkbook(await response.Content.ReadAsStreamAsync());
            return book.GetSheetAt(0).Cast<IRow>().SelectMany(row => row.Cells).ToArray();
        }

        var safe = await ExportAsync(reader);
        Assert.Contains(safe, cell => cell.CellType == CellType.String && cell.StringCellValue == "Проверочная строка");
        AssertNoEstimateCosts(string.Join("\n", safe.Select(cell => cell.ToString())));
        Assert.Contains(await ExportAsync(open), cell => cell.CellType == CellType.Numeric && cell.NumericCellValue == 61743d);
    }

    private static async Task CheckEstimateSourceAsync(IServiceProvider services, Guid sourceId)
    {
        var user = Guid.NewGuid();
        var all = DataAccess.Of(user, "Сметчик", [PlanModule.EstimateRead, PlanModule.EstimateCost], ["plan"]);
        var restricted = DataAccess.Of(user, "Сметчик", [PlanModule.EstimateRead], ["plan"]);
        var stored = await services.GetRequiredService<AppDbContext>().DataSetSources.FindAsync(sourceId);
        Assert.Equal(DataSetSource.UnstoredRowCount, stored!.CachedRowCount);
        AssertNoEstimateCosts(stored.CachedSchema);

        // Этот же сервис читает строки и схему для инструментов MCP.
        var snapshot = services.GetRequiredService<IDataSnapshotService>();
        var opened = await snapshot.GetSourceAsync(sourceId, all, default);
        Assert.Contains("61743", Assert.Single(opened!.Columns, c => c.Name == CustomCost).SampleValues);
        var published = await snapshot.GetRowsAsync(sourceId, 0, 50, all, ct: default);
        Assert.Equal("61743", Assert.Single(published!.Rows)[CustomCost]);
        var metadata = await snapshot.GetSourceAsync(sourceId, restricted, default);
        Assert.Empty(Assert.Single(metadata!.Columns, c => c.Name == CustomCost).SampleValues);
        AssertNoEstimateCosts(JsonSerializer.Serialize(metadata));
        var rows = await snapshot.GetRowsAsync(sourceId, 0, 50, restricted, ct: default);
        var safeRow = Assert.Single(rows!.Rows);
        Assert.Equal("Проверочная строка", safeRow[EstimateRowName]);
        Assert.All(ProtectedEstimateColumns, key => Assert.False(safeRow.ContainsKey(key)));
        AssertNoEstimateCosts(JsonSerializer.Serialize(rows));
    }

    private static void AssertNoEstimateCosts(string? value)
    {
        Assert.NotNull(value);
        foreach (var marker in new[] { "18713", "93565", "61743", "Защищённый шифр", "содержимое поля заказчика" })
            Assert.DoesNotContain(marker, value);
    }

    private static async Task<JsonElement> ReadMcpAsync(HttpClient client, string name, Guid sourceId)
    {
        var result = await McpTestClient.CallAsync(client, "tools/call", new { name, arguments = new { sourceId } });
        var body = Assert.Single(result.GetProperty("content").EnumerateArray()).GetProperty("text").GetString()!;
        using var parsed = JsonDocument.Parse(body);
        return parsed.RootElement.Clone();
    }
}
