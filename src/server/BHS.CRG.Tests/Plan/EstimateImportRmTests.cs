using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Modules.Exchange;
using BHS.CRG.Modules.Plan.Data;
using BHS.CRG.Modules.Plan.GrandSmeta;
using BHS.CRG.Tests.Integration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static BHS.CRG.Tests.Plan.GrandSmetaSamples;

namespace BHS.CRG.Tests.Plan;

[Collection(PlanOnlyCollection.Name)]
public class EstimateImportRmTests(PlanOnlyHost host)
{
    [Fact]
    public async Task РМ_от_файла_до_редакции_сохраняет_деньги_и_действующую_редакцию()
    {
        var site = await EstimateSeed.SiteAsync(host);
        var editor = await EstimateImportFlow.EditorAsync(host);
        var costEditor = await EstimateImportFlow.CostEditorAsync(host);
        var before = await ResourceCostFlow.ImportAsync(costEditor, site.Construction, RmRecorded);
        var after = await ResourceCostFlow.ImportAsync(costEditor, site.Construction, RmWithoutTotals, before.Estimate, reader: editor);
        var recorded = LocalEstimateReader.Read(Open(RmRecorded));

        Assert.DoesNotContain("computedTotals", EstimateImportFlow.Marks(before.Report));
        Assert.Contains("computedTotals", EstimateImportFlow.Marks(after.Report));
        var summary = after.Report.GetProperty("summary");
        Assert.Equal("rm", summary.GetProperty("method").GetString());
        Assert.Equal(recorded.Totals.Total, summary.GetProperty("cost").GetProperty("total").GetDecimal());
        Assert.False(summary.GetProperty("cost").TryGetProperty("estimateTotal", out var limit) && limit.ValueKind != JsonValueKind.Null);
        foreach (var path in new[] { $"/api/plan/revisions/{after.Revision}/rows", $"/api/plan/revisions/{after.Revision}/materials" })
            ResourceCostFlow.NoMoney(await editor.GetFromJsonAsync<JsonElement>(path));

        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PlanDbContext>();
        var originalRows = await RowsAsync(db, before.Revision);
        var computedRows = await RowsAsync(db, after.Revision);
        Assert.Equal(recorded.Positions.Select(p => (p.Number, (decimal?)p.Total)), computedRows.Select(r => (r.Number, r.Total)));
        Assert.Equal(originalRows.Select(r => (r.Number, r.Total)), computedRows.Select(r => (r.Number, r.Total)));
        Assert.Equal(before.Revision, await EstimateSeed.CurrentRevisionAsync(host, before.Estimate));

        var labor = await (from l in db.EstimateRowLabor.AsNoTracking()
                           join r in db.EstimateRows.AsNoTracking() on l.RowId equals r.Id
                           where r.RevisionId == after.Revision
                           orderby r.Order
                           select l.ManHours).ToListAsync();
        Assert.Equal(recorded.Positions.Select(p => decimal.Round(p.Labor ?? 0m, 4, MidpointRounding.AwayFromZero)), labor);

        var work = recorded.Positions.First(p => p.Materials.Count > 1);
        var computed = LocalEstimateReader.Read(Open(RmWithoutTotals)).Positions.ToDictionary(p => p.Number);
        var materials = await ResourceCostFlow.StoredAsync(host, after.Revision, work.Number);
        Assert.Equal(computed[work.Number].Materials.Select(m => m.Cost), materials.Select(m =>
            new ResourceCost(m.UnitPrice, m.Amount, m.UnitPriceBasis, m.AmountBasis)));
        var own = recorded.Positions.First(p => p.MarketAnalysis is not null && p.Materials.Count == 0);
        var saved = Assert.Single(await ResourceCostFlow.StoredAsync(host, after.Revision, own.Number));
        Assert.Equal(own.MarketAnalysis!.Price, saved.UnitPrice);
        Assert.Equal(own.Total, saved.Amount);
        Assert.Equal(ResourceTaxBasis.ExcludingVat, saved.UnitPriceBasis);
        Assert.Equal(ResourceTaxBasis.ExcludingVat, saved.AmountBasis);
    }

    [Fact]
    public async Task Отказ_РМ_не_создаёт_редакцию_а_частичный_файл_требует_согласия()
    {
        var site = await EstimateSeed.SiteAsync(host);
        var editor = await EstimateImportFlow.CostEditorAsync(host);
        var rejected = await EstimateImportFlow.OutcomeAsync(editor,
            await EstimateImportFlow.UploadAsync(editor, site.Construction, RimDirectWithoutTotals));
        Assert.Equal("rejected", rejected.GetProperty("state").GetString());
        Assert.Equal(HttpStatusCode.Conflict,
            (await editor.SendAsync(EstimateImportFlow.Commit(EstimateImportFlow.Id(rejected), Version(rejected), acceptPartial: true))).StatusCode);

        var text = DataXmlText(RmWithoutTotals);
        const string prefix = "<PriceCurr Value=\"";
        var price = text.IndexOf(prefix, StringComparison.Ordinal);
        Assert.True(price >= 0);
        var end = text.IndexOf('"', price + prefix.Length);
        Assert.True(end >= 0);
        var broken = text[..(price + "<PriceCurr".Length)] + text[(end + 1)..];
        var partial = await EstimateImportFlow.OutcomeAsync(editor, await EstimateImportFlow.UploadAsync(editor,
            EstimateImportFlow.Form(Cp1251.GetBytes(broken), "Data.xml", site.Construction, newName: "Частичный РМ")));
        var id = EstimateImportFlow.Id(partial);
        Assert.Equal("parsed", partial.GetProperty("state").GetString());
        var missing = Assert.Single(partial.GetProperty("unparsed").EnumerateArray());
        Assert.Contains("PriceCurr: не задан Value", missing.GetProperty("reason").GetString());
        Assert.Contains("partial", EstimateImportFlow.Marks(partial));
        Assert.Equal(HttpStatusCode.Conflict, (await editor.SendAsync(EstimateImportFlow.Commit(id, Version(partial)))).StatusCode);
        Assert.Equal(HttpStatusCode.Created,
            (await editor.SendAsync(EstimateImportFlow.Commit(id, Version(partial), acceptPartial: true))).StatusCode);
    }

    private static string? Version(JsonElement report) => report.GetProperty("version").GetString();

    private static Task<List<EstimateRow>> RowsAsync(PlanDbContext db, Guid revision) => db.EstimateRows.AsNoTracking()
        .Where(r => r.RevisionId == revision).OrderBy(r => r.Order).ToListAsync();
}
