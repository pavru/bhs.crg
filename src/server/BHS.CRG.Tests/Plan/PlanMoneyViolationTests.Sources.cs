using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Api.Mcp;
using BHS.CRG.Domain.DataSets;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Tests.Mcp;
using Microsoft.Extensions.DependencyInjection;
using NPOI.SS.UserModel;
using NPOI.XSSF.UserModel;

namespace BHS.CRG.Tests.Plan;

public partial class PlanMoneyViolationTests
{
    [Theory]
    [InlineData("""{"total":1481481.47}""")]
    [InlineData("""{"total":"1 481 481,47"}""")]
    public async Task Проверки_находят_расчётную_цену_в_теле_отказа(string body)
    {
        using var json = JsonDocument.Parse(body);
        CheckMarkers(json.RootElement, "Разрешённый читатель", false, false, expectsSaleFromEstimate: true);

        var error = Assert.Throws<Xunit.Sdk.TrueException>(() =>
            CheckMarkers(json.RootElement, "Читатель без права", false, false));
        Assert.Contains("1481481.47", error.Message);

        using var response = new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent(body) };
        await Assert.ThrowsAsync<Xunit.Sdk.FalseException>(() => CheckRefusedFileAsync(response, "Отказ печати"));
    }

    [Fact]
    public void Все_инструменты_и_ресурсы_снимков_наборов_входят_в_денежный_обход()
    {
        using var client = host.CreateClient();
        var primitives = McpInventory.FromHost(host.Services);
        Assert.Equal(new[] { "get_dataset", "get_rows", "get_source", "list_datasets" },
            primitives.Where(item => item.Method.DeclaringType == typeof(DataSnapshotTools)).Select(item => item.Name).Order());
        Assert.Equal(new[] { "dataset", "source" },
            primitives.Where(item => item.Method.DeclaringType == typeof(DataSnapshotResources)).Select(item => item.Name).Order());
    }

    private async Task<Guid> SeedBindingAsync(Guid source, string column)
    {
        // Проверяем и сохранённую привязку, которая могла остаться после смены прав или правил записи.
        var owner = Guid.NewGuid();
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.DataSetBindings.Add(DataSetBinding.For(owner, source, null,
            JsonSerializer.Serialize(new Dictionary<string, string> { ["Значение"] = column })));
        await db.SaveChangesAsync();
        return owner;
    }

    private static async Task CheckDatasetCandidatesAsync(HttpClient client, string seat,
        (PublishedSource Source, bool ReadsTable, bool SeesCost, bool SeesSale)[] tables)
    {
        await CheckAsync("/api/datasets/system-candidates?scope=System", tables);
        foreach (var file in tables.GroupBy(table => table.Source.File))
            await CheckAsync($"/api/datasets/files/{file.Key}/source-candidates", file);

        async Task CheckAsync(string path, IEnumerable<(PublishedSource Source, bool ReadsTable, bool SeesCost, bool SeesSale)> expected)
        {
            using var response = await client.GetAsync(path);
            var readsDatasets = seat != "Installer";
            Assert.Equal(readsDatasets ? HttpStatusCode.OK : HttpStatusCode.Forbidden, response.StatusCode);
            if (!readsDatasets)
            {
                await CheckRefusedFileAsync(response, $"{seat}, GET {path}");
                return;
            }
            var candidates = await response.Content.ReadFromJsonAsync<JsonElement>();
            foreach (var (source, readsTable, seesCost, seesSale) in expected)
            {
                var marker = $"system:table:{source.Table.Split('/')[^1]}";
                var entries = candidates.EnumerateArray().Where(item => item.GetProperty("sheetOrPath").GetString() == marker).ToArray();
                var description = $"{seat}, GET {path}, {marker}";
                if (readsTable) Assert.Single(entries);
                else Assert.Empty(entries);
                Assert.False(!seesCost && entries.Any(entry => HasMarker(entry, EstimateCost)), $"{description}: себестоимость.");
                Assert.False(!seesSale && entries.Any(HasSaleMarker), $"{description}: цена продажи.");
            }
        }
    }

    private static async Task CheckPublishedExportsAndBindingsAsync(HttpClient client, string seat, PublishedSource source,
        bool readsDatasets, bool readsTable, bool seesCost, bool seesSale)
    {
        var bindingPath = $"/api/datasets/bindings?ownerId={source.BindingOwner}";
        using var bindingResponse = await client.GetAsync(bindingPath);
        Assert.Equal(readsDatasets ? HttpStatusCode.OK : HttpStatusCode.Forbidden, bindingResponse.StatusCode);
        if (readsDatasets)
        {
            var bindings = await bindingResponse.Content.ReadFromJsonAsync<JsonElement>();
            var metadata = Assert.Single(bindings.EnumerateArray()).GetProperty("source");
            Assert.Equal(source.Source, metadata.GetProperty("id").GetGuid());
            Assert.False(!seesCost && HasMarker(metadata, EstimateCost), $"{seat}, GET {bindingPath}: себестоимость.");
            Assert.False(!seesSale && HasSaleMarker(metadata), $"{seat}, GET {bindingPath}: цена продажи.");
        }
        else await CheckRefusedFileAsync(bindingResponse, $"{seat}, GET {bindingPath}");
        var preview = await CheckReadAsync(client, seat, $"/api/datasets/bindings/preview?ownerId={source.BindingOwner}",
            readsDatasets, seesCost, seesSale);
        if (readsDatasets)
            Assert.Equal(readsTable ? "scalar" : "error", Assert.Single(preview.EnumerateArray()).GetProperty("mode").GetString());

        var exportPath = $"/api/datasets/sources/{source.Source}/export?format=xlsx";
        using var export = await client.GetAsync(exportPath);
        Assert.True(export.StatusCode == (readsTable ? HttpStatusCode.OK : HttpStatusCode.Forbidden),
            $"{seat}, GET {exportPath}: {export.StatusCode}.");
        if (readsTable) await CheckWorkbookAsync(export, $"{seat}, GET {exportPath}", seesCost, seesSale);
        else await CheckRefusedFileAsync(export, $"{seat}, GET {exportPath}");
    }

    private static async Task CheckWorkbookAsync(HttpResponseMessage response, string description,
        bool seesCost, bool seesSale, string? rowLabel = null, bool requireNumeric = false)
    {
        using var stream = await response.Content.ReadAsStreamAsync();
        using var workbook = new XSSFWorkbook(stream);
        var rows = workbook.GetSheetAt(0).Cast<IRow>().ToArray();
        Assert.True(rows.Length >= 2, $"{description}: книга без строк данных.");
        var cells = rows.SelectMany(row => row.Cells).ToArray();
        if (rowLabel is not null)
            Assert.Contains(cells, cell => cell.CellType == CellType.String && cell.StringCellValue == rowLabel);
        CheckAmount(EstimateCost, seesCost);
        CheckAmount(SalePrice, seesSale);
        if (!seesSale) CheckAmount(SalePriceFromEstimate, false);

        void CheckAmount(decimal marker, bool expected)
        {
            var numeric = cells.Any(cell => cell.CellType == CellType.Numeric && cell.NumericCellValue == (double)marker);
            var textual = cells.Any(cell => cell.CellType == CellType.String && HasFormattedMarker(cell.StringCellValue, marker));
            Assert.True(expected ? numeric || !requireNumeric && textual : !numeric && !textual,
                $"{description}: метка {marker}, ожидалось присутствие: {expected}.");
        }
    }

    private static async Task CheckRefusedFileAsync(HttpResponseMessage response, string description)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.False(HasFormattedMarker(text, EstimateCost) || HasFormattedMarker(text, SalePrice)
            || HasFormattedMarker(text, SalePriceFromEstimate), description);
    }
}
