using System.Net;
using System.Text.Json.Nodes;
using BHS.CRG.Infrastructure.Onec;

namespace BHS.CRG.Tests.Onec;

public sealed partial class OnecNomenclatureReaderTests
{
    [Fact]
    public async Task Broken_classifier_blocks_nomenclature_with_unit_references_but_not_projects()
    {
        using var remote = new OnecStub(request =>
            request.Query.GetValueOrDefault("$top") == "1" || request.Path == "Catalog_Проекты" ? Json(Empty)
            : request.Path == Units ? new HttpResponseMessage(HttpStatusCode.Forbidden) : null);

        var results = await new OnecNomenclatureReader(remote).ReadSnapshotsAsync(Connection(),
            OnecSnapshotScope.Stock | OnecSnapshotScope.Projects, default);
        var stock = Assert.Single(results, result => result.Kind == OnecSnapshotKind.Nomenclature);
        Assert.Equal("source-access-denied", stock.Error);
        Assert.Empty(stock.Rows);
        Assert.Null(Assert.Single(results, result => result.Kind == OnecSnapshotKind.Projects).Error);
    }

    [Fact]
    public async Task Shared_collection_keeps_separate_paths_and_units_include_unreferenced_rows()
    {
        var fixture = JsonNode.Parse(Fixture("nomenclature-page-1.json"))!["value"]!.AsArray();
        fixture[0]!["ТипНоменклатуры"] = "";
        var stock = fixture[1]!;
        stock["ТипНоменклатуры"] = "Запас";
        var workType = CopyRow(stock, "10000000-0000-4000-8000-000000000003", "ВидРабот");
        var work = CopyRow(stock, "10000000-0000-4000-8000-000000000004", "Работа");
        var unknown = CopyRow(stock, "10000000-0000-4000-8000-000000000005", "НовыйТип");
        fixture.Add(workType);
        fixture.Add(work);
        fixture.Add(unknown);
        var unit = JsonNode.Parse(Fixture("unit-by-key.json"))!;
        var unused = unit.DeepClone();
        unused["Ref_Key"] = "30000000-0000-4000-8000-000000000002";
        unused["НаименованиеПолное"] = "";
        using var remote = new OnecStub(request =>
        {
            if (request.Query.GetValueOrDefault("$top") == "1")
                return Json(Empty);
            return (request.Path, request.Skip) switch
            {
                (Nomenclature, "0") => Json(new JsonObject { ["value"] = fixture.DeepClone() }.ToJsonString()),
                (Nomenclature, "5") => Json(Empty),
                (Units, "0") => Json(new JsonObject { ["value"] = new JsonArray(unit, unused) }.ToJsonString()),
                (Units, "2") => Json(Empty),
                _ => null
            };
        });
        var results = await new OnecNomenclatureReader(remote).ReadSnapshotsAsync(Connection(),
            OnecSnapshotScope.Stock | OnecSnapshotScope.WorkTypes | OnecSnapshotScope.Units, default);
        Assert.All(results, result => Assert.Null(result.Error));
        var rows = results.Single(result => result.Kind == OnecSnapshotKind.Nomenclature).Rows;
        var stockRows = rows.Where(row => row.Kind == OnecEntityKind.Nomenclature &&
            row.VisibleIn.HasFlag(OnecSnapshotScope.Stock)).ToArray();
        var workRows = rows.Where(row => row.Kind == OnecEntityKind.Nomenclature &&
            row.VisibleIn.HasFlag(OnecSnapshotScope.WorkTypes)).ToArray();
        Assert.Equal(stockRows.Single(row => row.IsFolder).RefKey, stockRows.Single(row => !row.IsFolder).ParentKey);
        Assert.Equal(workRows.Single(row => row.IsFolder).RefKey, workRows.Single(row => !row.IsFolder).ParentKey);
        Assert.Equal("Запас", stockRows.Single(row => !row.IsFolder).ItemType);
        Assert.Equal("ВидРабот", workRows.Single(row => !row.IsFolder).ItemType);
        Assert.Equal(OnecSnapshotScope.None, rows.Single(row => row.ItemType == "Работа").VisibleIn);
        Assert.Equal(OnecSnapshotScope.None, rows.Single(row => row.ItemType == "НовыйТип").VisibleIn);
        var units = results.Single(result => result.Kind == OnecSnapshotKind.Units).Rows;
        Assert.Equal(2, units.Count);
        Assert.Equal("", units.Single(row => row.RefKey != Guid.Parse(UnitKey)).FullDescription);
        Assert.Single(remote.Requests, request => request.Path == Nomenclature && request.Skip == "0" &&
            request.Query["$top"] == "50");
    }

    private static JsonNode CopyRow(JsonNode original, string key, string type)
    {
        var row = original.DeepClone();
        row["Ref_Key"] = key;
        row["ТипНоменклатуры"] = type;
        return row;
    }
}
