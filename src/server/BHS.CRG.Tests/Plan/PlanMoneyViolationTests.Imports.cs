using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Modules.Plan;
using BHS.CRG.Modules.Plan.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Plan;

public partial class PlanMoneyViolationTests
{
    private const string OfferCustomAmount = "Plan29CustomerAmount";
    private const string AttachmentWork = "Синтетическая позиция Plan-29";

    private sealed record ImportedFiles(Guid Calculation, Guid Conjuncture, Guid Volume, byte[] ConjunctureFile, byte[] VolumeFile);

    private static async Task<ImportedFiles> SeedImportsAsync(HttpClient editor, Guid construction, Guid estimate)
    {
        var amount = EstimateCost.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var calculation = DocumentXml("340", $"""
            <Position SysID="2" PriceLevel="Curr" Number="1" Code="ГЭСНм08-02-399-01" Caption="{AttachmentWork}" Units="м">
              <Quantity Fx="1" Result="1" />
              <Itog><ItogBim><Itog DataType="TotalWithNP" TotalBase="{amount}" TotalCurr="{amount}" /></ItogBim></Itog>
            </Position>
            <Itog><ItogBim><Itog DataType="ChapterTotal" PZ="{amount}" /></ItogBim></Itog>
            """);
        var uploaded = await EstimateImportFlow.UploadAsync(editor,
            EstimateImportFlow.Form(calculation, "plan29-estimate.xml", construction, estimate));
        var parsed = await EstimateImportFlow.OutcomeAsync(editor, uploaded);
        Assert.True(parsed.GetProperty("state").GetString() == "parsed", parsed.GetRawText());
        Assert.True(HasMarker(parsed, EstimateCost), parsed.GetRawText());

        var conjuncture = DocumentXml("354", $"""
            <Position SysID="2" Number="1" Caption="{AttachmentWork}" Units="м">
              <Items><Item Number="1" Caption="Синтетическое предложение" Units="м" OptPrice="{amount}" OptPriceWithVAT="{amount}" /></Items>
            </Position>
            """);
        var volume = DocumentXml("350", $"""
            <Position SysID="2" Number="1" Caption="{AttachmentWork}" Units="м"><Quantity Fx="2" Result="2" /></Position>
            """);
        return new(EstimateImportFlow.Id(parsed), await AttachAsync(conjuncture, "plan29-analysis.xml"),
            await AttachAsync(volume, "plan29-volumes.xml"), conjuncture, volume);

        async Task<Guid> AttachAsync(byte[] bytes, string name)
        {
            var report = await ConjunctureFlow.ParsedAsync(editor, estimate, bytes, name);
            using var accepted = await ConjunctureFlow.AcceptAsync(editor, estimate, EstimateImportFlow.Id(report));
            Assert.True(accepted.StatusCode == HttpStatusCode.Created, await accepted.Content.ReadAsStringAsync());
            return (await accepted.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("attachment").GetProperty("id").GetGuid();
        }
    }

    private static byte[] DocumentXml(string kind, string position) => Encoding.UTF8.GetBytes($$"""
        <?xml version="1.0" encoding="utf-8"?>
        <Document Generator="GrandSmeta" ProgramVersion="16.2.2.59464" DocumentType="{2B0470FD-477C-4359-9F34-EEBE36B7D{{kind}}}">
          <Properties LocNum="PLAN-29" Description="Синтетическая фикстура Plan-29" />
          {{(kind == "350" ? "<Parameters />" : "")}}
          <Chapters><Chapter{{(kind == "340" ? " SysID=\"1\"" : "")}} Caption="Тестовый раздел">{{position}}</Chapter></Chapters>
        </Document>
        """);

    private async Task SeedTaxAndCustomOfferAsync(HttpClient manager, Guid construction, Guid workType, DateOnly date)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var offerType = await db.DocumentTypes.SingleAsync(type => type.Code == PlanRecordTypes.OfferCode);
        var previous = offerType.Schema.RootElement.GetRawText();
        var schema = JsonNode.Parse(previous)!.AsObject();
        schema["fields"]!.AsArray().Add(JsonSerializer.SerializeToNode(new { key = OfferCustomAmount, type = "number" }));
        offerType.UpdateSchema(JsonSerializer.SerializeToDocument(schema));
        await db.SaveChangesAsync();
        try
        {
            using var created = await manager.PostAsJsonAsync($"{Offers}/from-pricelist", new
            {
                constructionId = construction, date, vatMode = "on-top", vatRate = 100m,
                data = new Dictionary<string, decimal> { [OfferCustomAmount] = SalePrice },
                lines = new[] { new { workTypeId = workType, volume = 1m } },
            });
            Assert.True(created.StatusCode == HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var offer = await created.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(SalePrice, offer.GetProperty("data").GetProperty(OfferCustomAmount).GetDecimal());
        }
        finally
        {
            offerType.UpdateSchema(JsonDocument.Parse(previous));
            await db.SaveChangesAsync();
        }
    }

    private async Task<Guid> MaterialIdAsync(Guid revision)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PlanDbContext>();
        return await (from material in db.EstimateRowMaterials
                      join row in db.EstimateRows on material.RowId equals row.Id
                      where row.RevisionId == revision
                      select material.Id).SingleAsync();
    }
}
