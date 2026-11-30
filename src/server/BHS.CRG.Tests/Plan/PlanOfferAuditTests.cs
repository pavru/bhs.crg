using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Application.Backup;
using BHS.CRG.Application.Common;
using BHS.CRG.Infrastructure.Backup;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Modules.Plan;
using BHS.CRG.Modules.Plan.Data;
using BHS.CRG.Modules.Plan.Endpoints;
using BHS.CRG.Tests.Integration;
using BHS.CRG.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace BHS.CRG.Tests.Plan;

[Collection(PlanOnlyCollection.Name)]
public class PlanOfferAuditTests(PlanOnlyHost host)
{
    [Fact]
    public async Task Шесть_операций_пишут_метаданные_а_история_версий_хранит_итог()
    {
        const decimal marker = 7654321.01m;
        var date = new DateOnly(2026, 11, 30);
        using var manager = await AccessProbe.SignInAsync(host, "ProjectManager", "plan33");
        var site = await EstimateSeed.SiteAsync(host);
        var row = await EstimateSeed.MatchedRowAsync(host, site, 1m, "Работа") with { Total = marker };
        var workType = row.WorkTypeId!.Value;
        var estimate = await EstimateSeed.EstimateAsync(host, site.Construction);
        var revision = await EstimateSeed.RevisionAsync(host, estimate, row);
        using var createdResponse = await manager.PostAsJsonAsync("/api/plan/offers", new { revisionId = revision.Id, date });
        var offer = await ReadAsync(createdResponse);
        var fromEstimate = offer.GetProperty("id").GetGuid();
        var edited = await WriteAsync(HttpMethod.Put, $"/api/plan/offers/{fromEstimate}", offer,
            new { date, vatMode = "on-top", vatRate = 17m });
        using (var refused = await WriteResponseAsync(HttpMethod.Put, $"/api/plan/offers/{fromEstimate}", offer,
                   new { date, vatMode = "none" }))
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        var marked = await WriteAsync(HttpMethod.Put, $"/api/plan/offers/{fromEstimate}/markups", edited, new { markup = 23m });
        var sent = await WriteAsync(HttpMethod.Post, $"/api/plan/offers/{fromEstimate}/send", marked, new { sentOn = date });
        await WriteAsync(HttpMethod.Post, $"/api/plan/offers/{fromEstimate}/versions", sent);
        var history = await manager.GetFromJsonAsync<JsonElement>($"/api/plan/offers/{fromEstimate}/versions");
        Assert.Equal(marked.GetProperty("money").GetProperty("total").GetDecimal(),
            Assert.Single(history.EnumerateArray()).GetProperty("total").GetDecimal());

        using var priceResponse = await manager.PutAsJsonAsync($"/api/plan/pricelist/{workType}",
            new { validFrom = date, price = marker });
        var initialPrice = await ReadAsync(priceResponse);
        using var listResponse = await manager.PostAsJsonAsync("/api/plan/offers/from-pricelist",
            new { constructionId = site.Construction, date, lines = new[] { new { workTypeId = workType, volume = 1m } } });
        var fromList = await ReadAsync(listResponse);
        var listId = fromList.GetProperty("id").GetGuid();
        await WriteAsync(HttpMethod.Put, $"/api/plan/pricelist/{workType}", initialPrice,
            new { validFrom = date, price = marker + 1m });
        var repriced = await RepriceAsync(fromList, changed: 1);
        var repeated = await RepriceAsync(repriced, changed: 0);
        using var deleted = await WriteResponseAsync(HttpMethod.Delete, $"/api/plan/offers/{listId}", repeated);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);

        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var targets = new[] { fromEstimate.ToString(), listId.ToString() };
        var log = (await db.ActivityRecords.AsNoTracking().Where(a => targets.Contains(a.TargetId!)).ToListAsync())
            .ToDictionary(a => a.Action);
        Assert.Equal("КП v1; версия 1; смета, редакция 1; строк 1", log[OfferActions.Created.Code].After);
        Assert.Equal("КП v1; версия 1; прайс-лист, цены на 30.11.2026; строк 1", log[OfferActions.CreatedFromPriceList.Code].After);
        Assert.Equal("КП v1; версия 1; цены на 30.11.2026; изменено строк: 1", log[OfferActions.RepricedFromPriceList.Code].After);
        Assert.Equal("КП v1; версия 1; изменены поля: режим НДС, ставка НДС", log[OfferActions.Changed.Code].After);
        Assert.Equal("КП v1; версия 1; уровни наценки: КП; изменено строк: 1", log[OfferActions.Markups.Code].After);
        Assert.Equal("КП v1; версия 1; черновик; основание: прайс-лист; строк 1", log[OfferActions.Deleted.Code].Before);
        Assert.Equal("КП v1; версия 1; до правки", log[OfferActions.Changed.Code].Before);
        Assert.Equal("КП v1; версия 1; до правки", log[OfferActions.Markups.Code].Before);
        Assert.Equal("версия 1, отправлено 30.11.2026", log[OfferActions.Sent.Code].After);
        Assert.Equal("черновик версии 2", log[OfferActions.NewVersion.Code].After);
        await PlanOfferAuditMaintenance.AtStartupAsync(db, NullLogger.Instance, default);

        using var auditor = await GrantedSignIn.WithPermissionsAsync(host, "core.audit.read");
        using var reader = await GrantedSignIn.WithPermissionsAsync(host, "core.audit.read", PlanModule.OfferRead);
        var route = $"/api/activity?action={OfferActions.Created.Code}&take=200";
        var hidden = await auditor.GetFromJsonAsync<JsonElement>(route);
        Assert.Equal(0, hidden.GetProperty("total").GetInt32());
        Assert.Empty(hidden.GetProperty("items").EnumerateArray());
        var visible = await reader.GetFromJsonAsync<JsonElement>(route);
        Assert.Contains(visible.GetProperty("items").EnumerateArray(),
            item => item.GetProperty("id").GetGuid() == log[OfferActions.Created.Code].Id);

        using var editor = await EstimateImportFlow.EditorAsync(host);
        var upload = await EstimateImportFlow.UploadAsync(editor, site.Construction, "lsr-16.2.0-vn");
        var parsed = await EstimateImportFlow.OutcomeAsync(editor, upload);
        var moduleDb = scope.ServiceProvider.GetRequiredService<PlanDbContext>();
        var importId = EstimateImportFlow.Id(parsed);
        var blobPath = await moduleDb.EstimateImports.Where(i => i.Id == importId).Select(i => i.BlobPath).SingleAsync();
        var entryName = $"blobs/{blobPath}";
        var backup = scope.ServiceProvider.GetRequiredService<BackupService>();
        var (snapshotStream, _) = await backup.ExportAsync(BackupScope.Full);
        await using var snapshotFile = snapshotStream;
        using var snapshotZip = new ZipArchive(snapshotStream, ZipArchiveMode.Read);
        var snapshot = await ReadManifestAsync(snapshotZip);
        var expectedFile = await ReadEntryAsync(snapshotZip, entryName);
        var historical = snapshot.ActivityLog!.Select(a => a.Id == log[OfferActions.Created.Code].Id
            ? a with { After = "смета «Синтетическая», редакция 1; строк 1; итого 7\u00a0654\u00a0321,01" }
            : a).ToArray();
        using var archive = new MemoryStream();
        using (var zip = new ZipArchive(archive, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var source in snapshotZip.Entries.Where(entry => entry.FullName.StartsWith("blobs/", StringComparison.Ordinal)))
            {
                await using var originalFile = source.Open();
                await using var archiveFile = zip.CreateEntry(source.FullName).Open();
                await originalFile.CopyToAsync(archiveFile);
            }
            await using var manifest = zip.CreateEntry("manifest.json").Open();
            await JsonSerializer.SerializeAsync(manifest, snapshot with { ActivityLog = historical });
        }
        var bytes = archive.ToArray();
        archive.Position = 0;
        var storage = scope.ServiceProvider.GetRequiredService<IBlobStorage>();
        await storage.DeleteAsync(blobPath, PlanModule.ModuleCode);
        Assert.Null(await storage.GetSizeAsync(blobPath, PlanModule.ModuleCode));
        var identity = await scope.ServiceProvider.GetRequiredService<InstanceIdentityStore>().ReadAsync(default);
        var restored = await backup.ImportAsync(archive, continueAtVersion: identity.Version);
        Assert.True(restored.Success, string.Join(Environment.NewLine, restored.Warnings));
        Assert.Equal(bytes, archive.ToArray());
        var (refreshedStream, _) = await backup.ExportAsync(BackupScope.Full);
        await using var refreshedFile = refreshedStream;
        using var refreshedZip = new ZipArchive(refreshedStream, ZipArchiveMode.Read);
        var refreshed = await ReadManifestAsync(refreshedZip);
        Assert.Equal(expectedFile, await ReadEntryAsync(refreshedZip, entryName));
        Assert.Equal(log[OfferActions.Created.Code].After,
            Assert.Single(refreshed.ActivityLog!, a => a.Id == log[OfferActions.Created.Code].Id).After);
        var restoredHistory = await manager.GetFromJsonAsync<JsonElement>($"/api/plan/offers/{fromEstimate}/versions");
        Assert.True(JsonElement.DeepEquals(history, restoredHistory));

        async Task<JsonElement> RepriceAsync(JsonElement value, int changed)
        {
            var url = $"/api/plan/offers/{listId}/reprice-from-pricelist";
            var preview = await WriteAsync(HttpMethod.Post, url, value, new { preview = true });
            var applied = await WriteAsync(HttpMethod.Post, url, value,
                new { previewToken = preview.GetProperty("previewToken").GetString() });
            Assert.Equal(changed, applied.GetProperty("changes").GetArrayLength());
            return applied.GetProperty("offer");
        }

        async Task<JsonElement> WriteAsync(HttpMethod method, string url, JsonElement current, object? body = null)
        {
            using var response = await WriteResponseAsync(method, url, current, body);
            return await ReadAsync(response);
        }

        async Task<HttpResponseMessage> WriteResponseAsync(HttpMethod method, string url, JsonElement current, object? body = null)
        {
            using var request = new HttpRequestMessage(method, url) { Content = body is null ? null : JsonContent.Create(body) };
            request.Headers.TryAddWithoutValidation("If-Match", current.GetProperty("version").GetString());
            return await manager.SendAsync(request);
        }
    }

    private static async Task<BackupManifest> ReadManifestAsync(ZipArchive zip)
    {
        await using var manifest = zip.GetEntry("manifest.json")!.Open();
        return (await JsonSerializer.DeserializeAsync<BackupManifest>(manifest))!;
    }

    private static async Task<byte[]> ReadEntryAsync(ZipArchive zip, string path)
    {
        await using var entry = zip.GetEntry(path)!.Open();
        using var content = new MemoryStream();
        await entry.CopyToAsync(content);
        return content.ToArray();
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {body}");
        return JsonSerializer.Deserialize<JsonElement>(body);
    }
}
