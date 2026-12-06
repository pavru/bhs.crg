using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using BHS.CRG.Api.Auth;
using BHS.CRG.Modules.Access;
using BHS.CRG.Modules.Exchange;
using BHS.CRG.Modules.Plan;
using BHS.CRG.Modules.Plan.Data;
using BHS.CRG.Tests.Integration;
using BHS.CRG.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using UglyToad.PdfPig;

namespace BHS.CRG.Tests.Plan;

public partial class PlanMoneyViolationTests(PlanMoneyTestHost host) : IClassFixture<PlanMoneyTestHost>
{
    internal const decimal EstimateCost = 1234567.89m;
    private const decimal SalePrice = 7654321.01m;
    private const decimal SalePriceFromEstimate = 1481481.47m;
    private const string PriceList = "/api/plan/pricelist";
    private const string Offers = "/api/plan/offers";
    private const string EstimateTable = "/api/tables/plan.estimate-rows";
    private const string OfferTable = "/api/tables/plan.offers";
    private const string ScheduleTable = "/api/tables/plan.schedule-works";
    private const string RowName = "Строка денежной проверки Plan-29";
    private const string ScheduleName = "График денежной проверки Plan-29";

    [Fact]
    public async Task Строки_сметы_прайс_лист_и_КП_соблюдают_свои_денежные_права()
    {
        var site = await EstimateSeed.SiteAsync(host, "Plan-29");
        var estimate = await EstimateSeed.EstimateAsync(host, site.Construction);
        var classifier = await EstimateSeed.ClassifierAsync(host);
        var row = await EstimateSeed.MatchedRowAsync(host, site, 1m, RowName) with
        {
            UnitCost = EstimateCost,
            Total = EstimateCost,
            Data = JsonSerializer.Serialize(new { Plan29 = EstimateCost }),
            Materials = [new EstimateMaterialDraft("Синтетический материал Plan-29", 1m, SourceUnit: "м",
                NomenclatureId: classifier.Nomenclature, UnitPrice: EstimateCost, Amount: EstimateCost)],
        };
        var revision = await EstimateSeed.RevisionAsync(host, estimate, row);
        var target = await EstimateSeed.RevisionAsync(host, estimate, row with { SourceVolume = 2m, Volume = 200m });
        var material = await MaterialIdAsync(revision.Id);

        using var manager = await SignInAsync("ProjectManager");
        var date = new DateOnly(2026, 11, 29);
        using var price = await manager.PutAsJsonAsync($"{PriceList}/{classifier.WorkType}",
            new { validFrom = date, price = SalePrice });
        Assert.Equal(HttpStatusCode.OK, price.StatusCode);
        using var created = await manager.PostAsJsonAsync($"{Offers}/from-pricelist", new
        {
            constructionId = site.Construction, date,
            lines = new[] { new { workTypeId = classifier.WorkType, volume = 1m } },
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var draft = await created.Content.ReadFromJsonAsync<JsonElement>();
        var offer = draft.GetProperty("id").GetGuid();
        var offerNumber = draft.GetProperty("number").GetString()!;
        var sent = await ChangeOfferAsync(manager, offer, draft, "send", JsonContent.Create(new { sentOn = date }));
        var nextDraft = await ChangeOfferAsync(manager, offer, sent, "versions", content: null);
        var sentAgain = await ChangeOfferAsync(manager, offer, nextDraft, "send", JsonContent.Create(new { sentOn = date }));
        Assert.Equal(2, sentAgain.GetProperty("currentVersion").GetInt32());
        Assert.Equal("sent", sentAgain.GetProperty("status").GetString());
        using var linked = await manager.PostAsJsonAsync(Offers, new { revisionId = revision.Id, date, markup = 20m });
        Assert.Equal(HttpStatusCode.Created, linked.StatusCode);
        var linkedOffer = (await linked.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        using var createdSchedule = await manager.PostAsJsonAsync("/api/plan/schedules", new
        {
            constructionId = site.Construction, revisionId = revision.Id, creationKey = Guid.NewGuid(), name = ScheduleName,
        });
        Assert.Equal(HttpStatusCode.Created, createdSchedule.StatusCode);
        var schedule = (await createdSchedule.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var estimateFilter = Filter("КлючСметы", estimate.ToString());
        var offerFilter = Filter("Номер", offerNumber);
        using var publisher = await SignInAsync(SystemRoles.Admin);
        await SeedTaxAndCustomOfferAsync(manager, site.Construction, classifier.WorkType, date);
        var imports = await SeedImportsAsync(publisher, site.Construction, estimate);
        var remaining = new PlanReadFixtures(site.Construction, estimate, revision.Id, target.Id, material,
            classifier.Unit, schedule, linkedOffer, imports);
        var estimateSource = await PublishAsync(publisher, EstimateTable, "Строки сметы (Plan-29)", estimateFilter);
        var offerSource = await PublishAsync(publisher, OfferTable, "Реестр КП (Plan-29)", offerFilter);
        var scheduleFilter = Filter("КлючГрафика", schedule.ToString());
        var scheduleSource = await PublishAsync(publisher, ScheduleTable, "Работы графика (Plan-29)", scheduleFilter);
        var types = await publisher.GetFromJsonAsync<JsonElement>("/api/document-types");
        var scheduleType = Assert.Single(types.EnumerateArray(), type => type.GetProperty("code").GetString() == PlanRecordTypes.ScheduleCode)
            .GetProperty("id").GetGuid();
        await CheckOfferActivityAsync(publisher, offerNumber);

        await CheckSeatAsync(manager, "Менеджер проекта", readsEstimates: true, seesEstimateCost: false, readsOffers: true, readsSchedule: true);
        using var estimator = await SignInAsync("Estimator");
        await CheckSeatAsync(estimator, "Сметчик", readsEstimates: true, seesEstimateCost: true, readsOffers: false);
        await CheckSystemSeatAsync("Executive", readsEstimates: true, seesEstimateCost: true, readsOffers: true, readsSchedule: true);
        await CheckSystemSeatAsync("Supplier", readsEstimates: false, seesEstimateCost: false, readsOffers: false);
        await CheckSystemSeatAsync("Installer", readsEstimates: false, seesEstimateCost: false, readsOffers: false);
        await CheckSystemSeatAsync(SystemRoles.IdEngineer, readsEstimates: false, seesEstimateCost: false, readsOffers: false);

        var estimatorPermissions = (await AccessProbe.AccessAsync(estimator)).Permissions;
        Assert.Contains(PlanModule.EstimateCost, estimatorPermissions);
        using var limitedEstimator = await GrantedSignIn.WithPermissionsAsync(host,
            [.. estimatorPermissions.Where(permission => permission != PlanModule.EstimateCost)]);
        await CheckSeatAsync(limitedEstimator, "Сметчик без себестоимости", readsEstimates: true, seesEstimateCost: false, readsOffers: false);
        await CheckReadAsync(publisher, "Читатель пересчёта с обоими правами",
            $"{Offers}/{linkedOffer}/rebase-preview?revisionId={target.Id}", true, true, false, expectsSaleFromEstimate: true);
        using (var scope = host.Services.CreateScope())
        {
            await PlanMoneyViolationStorageTests.CheckSeededColumnsAsync(
                scope.ServiceProvider.GetRequiredService<PlanDbContext>(), EstimateCost, SalePrice);
        }

        async Task CheckSystemSeatAsync(string role, bool readsEstimates, bool seesEstimateCost, bool readsOffers, bool readsSchedule = false)
        {
            using var client = await SignInAsync(role);
            await CheckSeatAsync(client, role, readsEstimates, seesEstimateCost, readsOffers, readsSchedule);
        }

        async Task CheckSeatAsync(HttpClient client, string seat, bool readsEstimates, bool seesEstimateCost, bool readsOffers,
            bool readsSchedule = false)
        {
            var observed = new HashSet<string>(StringComparer.Ordinal);
            var rows = await ReadAsync($"/api/plan/revisions/{revision.Id}/rows", readsEstimates, seesEstimateCost, false);
            if (readsEstimates && !seesEstimateCost)
            {
                var hidden = Assert.Single(rows.GetProperty("hidden").EnumerateArray(),
                    part => part.GetProperty("code").GetString() == "cost");
                Assert.Equal(PlanModule.EstimateCost, hidden.GetProperty("permission").GetString());
                Assert.False(Assert.Single(rows.GetProperty("items").EnumerateArray()).TryGetProperty("cost", out _));
            }

            await ReadAsync($"/api/plan/estimates/{estimate}", readsEstimates, seesEstimateCost, false);
            await ReadAsync($"/api/plan/estimates?constructionId={site.Construction}",
                readsEstimates, seesEstimateCost, false);
            var groups = await ReadAsync($"/api/plan/revisions/{revision.Id}/materials", readsEstimates, seesEstimateCost, false);
            var groupKey = readsEstimates
                ? Assert.Single(groups.GetProperty("items").EnumerateArray()).GetProperty("key").GetString()!
                : "unavailable";
            await ReadAsync($"/api/plan/revisions/{revision.Id}/materials/occurrences?key={Uri.EscapeDataString(groupKey)}",
                readsEstimates, seesEstimateCost, false);
            foreach (var path in new[]
            {
                $"/api/plan/estimates/{estimate}/derivatives",
                $"/api/plan/revisions/{revision.Id}/sections",
                "/api/plan/rate-matches",
                "/api/plan/resource-matches",
            })
                await ReadAsync(path, readsEstimates, false, false);
            await ReadAsync($"/api/plan/revisions/{revision.Id}/distribution", readsEstimates, false, false);
            var progress = await ReadAsync($"/api/constructions/{site.Construction}/progress",
                readsEstimates, false, false);
            if (readsEstimates)
            {
                var costs = progress.GetProperty("costs");
                Assert.Equal("not-connected", costs.GetProperty("state").GetString());
                Assert.False(costs.TryGetProperty("totals", out _));
            }
            await CheckScheduleAsync(client, seat, site.Construction, schedule, scheduleType, readsSchedule, ReadAsync);
            var editsEstimates = seat is "Сметчик" or "Сметчик без себестоимости";
            var editsOffersAndSchedules = seat == "Менеджер проекта";
            await CheckRemainingPlanReadsAsync(client, seat, remaining, readsEstimates, seesEstimateCost, readsSchedule,
                editsEstimates, editsOffersAndSchedules, ReadAsync, observed);
            await ReadAsync($"{PriceList}?date={date:yyyy-MM-dd}", readsOffers, false, readsOffers);
            await ReadAsync($"{Offers}/{offer}", readsOffers, false, readsOffers);
            await ReadAsync($"{Offers}?constructionId={site.Construction}", readsOffers, false, readsOffers);
            await ReadAsync($"{Offers}/{offer}/versions", readsOffers, false, readsOffers);
            await ReadAsync($"{Offers}/{linkedOffer}", readsOffers, readsOffers && seesEstimateCost, false, readsOffers);
            await CheckEstimateTableAsync(client, seat, estimateFilter, readsEstimates, seesEstimateCost);
            await ReadAsync($"{OfferTable}?filter={Uri.EscapeDataString(offerFilter)}", readsOffers, false, readsOffers);
            var graphTable = await ReadAsync($"{ScheduleTable}?filter={Uri.EscapeDataString(scheduleFilter)}",
                readsSchedule, false, false);
            if (readsSchedule) Assert.NotEmpty(graphTable.GetProperty("rows").EnumerateArray());
            await CheckTableExportAsync(client, seat, OfferTable, offerFilter, ["Номер", "Итого"], readsOffers,
                false, readsOffers, offerNumber);
            await CheckTableExportAsync(client, seat, ScheduleTable, scheduleFilter, ["График", "Работа"], readsSchedule,
                false, false, ScheduleName);
            await CheckPlannedWorksAsync(client, seat, site.Construction, seesEstimateCost);
            await CheckDatasetCandidatesAsync(client, seat,
                [(estimateSource, readsEstimates, seesEstimateCost, false), (offerSource, readsOffers, false, readsOffers),
                 (scheduleSource, readsSchedule, false, false)]);
            await CheckSourceAsync(client, seat, estimateSource, readsEstimates, seesEstimateCost, false);
            await CheckSourceAsync(client, seat, offerSource, readsOffers, false, readsOffers);
            await CheckSourceAsync(client, seat, scheduleSource, readsSchedule, false, false);
            var search = await ReadAsync("/api/search?q=Plan-29", true, false, false);
            Assert.Equal(JsonValueKind.Array, search.GetProperty("groups").ValueKind);
            var notifications = await ReadAsync("/api/notifications", true, false, false);
            Assert.Equal(JsonValueKind.Array, notifications.GetProperty("items").ValueKind);
            await CheckOfferPrintAsync(client, seat, offer, readsOffers, SalePrice);
            await CheckOfferPrintAsync(client, seat, linkedOffer, readsOffers, SalePriceFromEstimate);

            AssertWalkedPlanRoutes(seat, observed);

            async Task<JsonElement> ReadAsync(string path, bool allowed, bool cost, bool sale, bool expectsSaleFromEstimate = false)
            {
                var answer = await CheckReadAsync(client, seat, path, allowed, cost, sale, expectsSaleFromEstimate);
                observed.Add(path.Split('?', 2)[0]);
                return answer;
            }
        }
    }

    private Task<HttpClient> SignInAsync(string role) => AccessProbe.SignInAsync(host, role, "plan29");

    private async Task CheckOfferActivityAsync(HttpClient publisher, string offerNumber)
    {
        const string path = "/api/activity?action=plan.offer.created-from-pricelist";
        var visible = await publisher.GetFromJsonAsync<JsonElement>(path);
        Assert.False(HasMarker(visible, EstimateCost));
        Assert.Contains(visible.GetProperty("items").EnumerateArray(),
            item => item.GetProperty("target").GetString()?.Contains(offerNumber, StringComparison.Ordinal) == true);

        using var restricted = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.AuditRead, PlanModule.EstimateRead);
        var hidden = await CheckReadAsync(restricted, "Читатель журнала без права на КП", path, true, false, false);
        Assert.DoesNotContain(hidden.GetProperty("items").EnumerateArray(),
            item => item.GetProperty("target").GetString()?.Contains(offerNumber, StringComparison.Ordinal) == true);
    }

    private static async Task CheckScheduleAsync(HttpClient client, string seat, Guid construction, Guid schedule, Guid type,
        bool readsSchedule, PlanJsonRead readPlan)
    {
        var header = await readPlan($"/api/plan/schedules/{schedule}", readsSchedule, false, false);
        if (readsSchedule)
        {
            Assert.Equal(schedule, header.GetProperty("id").GetGuid());
            Assert.Equal(ScheduleName, header.GetProperty("name").GetString());
        }

        await readPlan($"/api/plan/schedules?constructionId={construction}", readsSchedule, false, false);
        await readPlan("/api/plan/calendars/company/2026", readsSchedule, false, false);
        await readPlan($"/api/plan/calendars/constructions/{construction}", readsSchedule, false, false);

        var catalog = seat != "Installer";
        var metadata = await CheckReadAsync(client, seat, $"/api/document-types/{type}", catalog, false, false);
        var records = await CheckReadAsync(client, seat,
            $"/api/common-data?purpose=display&typeId={type}&scope=Construction&scopeId={construction}", catalog, false, false);
        if (catalog)
        {
            Assert.Equal(PlanRecordTypes.ScheduleCode, metadata.GetProperty("code").GetString());
            Assert.Empty(records.EnumerateArray());
        }

        using var byId = await client.GetAsync($"/api/common-data/{schedule}");
        Assert.Equal(catalog ? HttpStatusCode.NotFound : HttpStatusCode.Forbidden, byId.StatusCode);
        await CheckRefusedFileAsync(byId, $"{seat}, GET /api/common-data/{schedule}");
    }

    private async Task CheckPlannedWorksAsync(HttpClient client, string seat, Guid construction, bool seesEstimateCost)
    {
        var access = await AccessProbe.AccessAsync(client);
        var keys = access.Permissions.Concat(access.Modules.Where(module => module.Available).Select(module => module.Code));
        using var scope = host.Services.CreateScope();
        var port = scope.ServiceProvider.GetRequiredService<IModuleContracts>();
        var reader = ModuleReader.Of(Guid.NewGuid(), seat, keys);
        var contract = Assert.IsType<ModuleContractAnswer<IPlannedWorks>.Connected>(port.Get<IPlannedWorks>()).Contract;
        var answer = Assert.IsType<ContractAnswer<PlannedWorksAnswer>.Shown>(
            await contract.ReadAsync(reader, new PlannedWorksQuery(construction))).Value;
        if (seesEstimateCost)
        {
            var cost = Assert.IsType<ContractAnswer<IReadOnlyList<PlannedCost>>.Shown>(answer.Cost);
            Assert.Equal(EstimateCost, Assert.Single(cost.Value).Total);
        }
        else
        {
            var hidden = Assert.IsType<ContractAnswer<IReadOnlyList<PlannedCost>>.Hidden>(answer.Cost);
            Assert.Equal(PlanModule.EstimateCost, hidden.Permission);
        }
    }

    private static string Filter(string column, string value) =>
        JsonSerializer.Serialize(new { type = "condition", column, op = "eq", value });

    private sealed record PublishedSource(Guid File, Guid Source, Guid BindingOwner, string Table);

    private async Task<PublishedSource> PublishAsync(HttpClient client, string table, string name, string filter)
    {
        using var response = await client.PostAsJsonAsync($"{table}/dataset", new { name, filter });
        response.EnsureSuccessStatusCode();
        var published = await response.Content.ReadFromJsonAsync<JsonElement>();
        var source = published.GetProperty("sourceId").GetGuid();
        var owner = await SeedBindingAsync(source, table == ScheduleTable ? "График" : "Итого");
        return new(published.GetProperty("fileId").GetGuid(), source, owner, table);
    }

    private static async Task CheckSourceAsync(HttpClient client, string seat, PublishedSource source,
        bool readsTable, bool seesCost, bool seesSale)
    {
        var listPath = $"/api/datasets/files/{source.File}/sources";
        using var listing = await client.GetAsync(listPath);
        var readsDatasets = seat != "Installer";
        Assert.Equal(readsDatasets ? HttpStatusCode.OK : HttpStatusCode.Forbidden, listing.StatusCode);
        if (readsDatasets)
        {
            // В общем системном наборе лежат оба источника. Сверяем образцы именно проверяемого источника.
            // Примеры берутся до фильтра. Для обязательного сигнала используем строки источника.
            var list = await listing.Content.ReadFromJsonAsync<JsonElement>();
            CheckSourceEntry(list, listPath);
        }
        else await CheckRefusedFileAsync(listing, $"{seat}, GET {listPath}");
        const string filesPath = "/api/datasets/files?scope=System";
        using var filesResponse = await client.GetAsync(filesPath);
        Assert.Equal(readsDatasets ? HttpStatusCode.OK : HttpStatusCode.Forbidden, filesResponse.StatusCode);
        if (readsDatasets)
        {
            var files = await filesResponse.Content.ReadFromJsonAsync<JsonElement>();
            var file = Assert.Single(files.EnumerateArray(), item => item.GetProperty("id").GetGuid() == source.File);
            CheckSourceEntry(file.GetProperty("sources"), filesPath);
        }
        else await CheckRefusedFileAsync(filesResponse, $"{seat}, GET {filesPath}");
        await CheckReadAsync(client, seat, $"/api/datasets/sources/{source.Source}/preview?maxRows=10", readsTable, seesCost, seesSale);
        await CheckPublishedExportsAndBindingsAsync(client, seat, source, readsDatasets, readsTable, seesCost, seesSale);

        await CheckMcpAsync("tools/call", new { name = "list_datasets", arguments = new { scope = "System" } },
            "content", "list_datasets", false, false, readsDatasets);
        await CheckMcpAsync("tools/call", new { name = "get_dataset", arguments = new { datasetId = source.File } },
            "content", "get_dataset", false, false, readsDatasets);
        await CheckMcpAsync("tools/call", new { name = "get_source", arguments = new { sourceId = source.Source } },
            "content", "get_source", seesCost, seesSale, readsDatasets, samples: true);
        await CheckMcpAsync("tools/call", new { name = "get_rows", arguments = new { sourceId = source.Source } },
            "content", "get_rows", seesCost, seesSale, readsTable);
        await CheckMcpAsync("resources/read", new { uri = $"bhs://dataset/{source.File}" },
            "contents", "dataset", false, false, readsDatasets);
        await CheckMcpAsync("resources/read", new { uri = $"bhs://source/{source.Source}" },
            "contents", "source", seesCost, seesSale, readsDatasets, samples: true);

        async Task CheckMcpAsync(string method, object arguments, string bodyKey, string name,
            bool showsCost, bool showsSale, bool expectsResult, bool samples = false)
        {
            var response = await McpTestClient.TryCallAsync(client, method, arguments);
            var description = $"{seat}, MCP {name} ({source.Source})";
            if (!response.TryGetProperty("result", out var result))
            {
                CheckRefusal();
                Assert.True(response.TryGetProperty("error", out _), $"{description}: ожидался результат либо отказ MCP.");
                CheckMarkers(response, description, false, false);
                return;
            }

            var content = Assert.Single(result.GetProperty(bodyKey).EnumerateArray()).GetProperty("text");
            if (result.TryGetProperty("isError", out var refused) && refused.ValueKind == JsonValueKind.True)
            {
                CheckRefusal();
                CheckMarkers(content, description, false, false);
                return;
            }
            using var payload = JsonDocument.Parse(content.GetString()!);
            var data = payload.RootElement;
            if (samples)
            {
                // Снимок берёт до трёх примеров до фильтра. Точную метку подтверждает get_rows.
                Assert.False(!showsCost && HasMarker(data, EstimateCost), $"{description}: метка себестоимости в примерах.");
                Assert.False(!showsSale && HasSaleMarker(data), $"{description}: метка цены продажи в примерах.");
                if (showsCost || showsSale)
                {
                    var total = Assert.Single(data.GetProperty("columns").EnumerateArray(),
                        column => column.GetProperty("name").GetString() == "Итого");
                    Assert.NotEmpty(total.GetProperty("sampleValues").EnumerateArray());
                }
            }
            else CheckMarkers(data, description, showsCost, showsSale);
            if (expectsResult && name != "get_rows")
            {
                var expectedId = name == "list_datasets" ? source.File : source.Source;
                Assert.Contains(expectedId.ToString(), payload.RootElement.GetRawText(), StringComparison.Ordinal);
            }
            if (readsTable && name == "get_rows")
                Assert.NotEmpty(payload.RootElement.GetProperty("rows").EnumerateArray());

            void CheckRefusal() => Assert.False(expectsResult,
                $"{description}: читателю таблицы нужен содержательный ответ.");
        }

        void CheckSourceEntry(JsonElement list, string path)
        {
            var entry = Assert.Single(list.EnumerateArray(), item => item.GetProperty("id").GetGuid() == source.Source);
            Assert.False(!seesCost && HasMarker(entry, EstimateCost), $"{seat}, GET {path}: метка себестоимости.");
            Assert.False(!seesSale && HasSaleMarker(entry), $"{seat}, GET {path}: метка цены продажи.");
        }
    }

    private static async Task CheckOfferPrintAsync(HttpClient client, string seat, Guid offer, bool readsOffers, decimal expectedSale)
    {
        var path = $"/api/print/{PlanRecordTypes.OfferCode}/{offer}";
        using var response = await client.PostAsync(path, null);
        var expected = readsOffers ? HttpStatusCode.OK : HttpStatusCode.Forbidden;
        Assert.True(expected == response.StatusCode, $"{seat}, POST {path}: ожидался {expected}, получен {response.StatusCode}.");
        if (!readsOffers)
        {
            await CheckRefusedFileAsync(response, $"{seat}, POST {path}");
            return;
        }

        Assert.Equal("application/pdf", response.Content.Headers.ContentType?.MediaType);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        using var pdf = PdfDocument.Open(bytes);
        var text = string.Join("\n", pdf.GetPages().Select(page => page.Text));
        Assert.True(HasFormattedMarker(text, expectedSale), $"{seat}, POST {path}: метка цены продажи отсутствует в PDF.");
        Assert.False(HasFormattedMarker(text, EstimateCost), $"{seat}, POST {path}: метка себестоимости в PDF.");
    }

    private static async Task<JsonElement> ChangeOfferAsync(HttpClient client, Guid offer, JsonElement current,
        string action, HttpContent? content)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{Offers}/{offer}/{action}") { Content = content };
        request.Headers.TryAddWithoutValidation("If-Match", current.GetProperty("version").GetString());
        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task CheckEstimateTableAsync(HttpClient client, string seat, string filter,
        bool readsEstimates, bool seesEstimateCost)
    {
        var table = await CheckReadAsync(client, seat, $"{EstimateTable}?filter={Uri.EscapeDataString(filter)}",
            readsEstimates, seesEstimateCost, seesSalePrice: false);
        if (readsEstimates)
            Assert.Equal(RowName, Assert.Single(table.GetProperty("rows").EnumerateArray())
                .GetProperty("НаименованиеСтроки").GetString());

        await CheckTableExportAsync(client, seat, EstimateTable, filter, ["НаименованиеСтроки", "СтоимостьЕдиницы", "Итого"],
            readsEstimates, seesEstimateCost, false, RowName);
    }

    private static async Task CheckTableExportAsync(HttpClient client, string seat, string table, string filter,
        string[] columns, bool allowed, bool seesCost, bool seesSale, string rowLabel)
    {
        var path = $"{table}/export";
        var description = $"{seat}, POST {path}";
        using var response = await client.PostAsJsonAsync(path, new { filter, columns });
        var expected = allowed ? HttpStatusCode.OK : HttpStatusCode.Forbidden;
        Assert.True(expected == response.StatusCode, $"{description}: ожидался {expected}, получен {response.StatusCode}.");
        if (allowed) await CheckWorkbookAsync(response, description, seesCost, seesSale, rowLabel, requireNumeric: true);
        else await CheckRefusedFileAsync(response, description);
    }

    private static async Task<JsonElement> CheckReadAsync(HttpClient client, string seat, string path,
        bool allowed, bool seesEstimateCost, bool seesSalePrice, bool expectsSaleFromEstimate = false)
    {
        using var response = await client.GetAsync(path);
        var expected = allowed ? HttpStatusCode.OK : HttpStatusCode.Forbidden;
        Assert.True(expected == response.StatusCode, $"{seat}, GET {path}: ожидался {expected}, получен {response.StatusCode}.");

        var raw = await response.Content.ReadAsStringAsync();
        if (!allowed && string.IsNullOrWhiteSpace(raw)) return default;

        using var json = JsonDocument.Parse(raw);
        CheckMarkers(json.RootElement, $"{seat}, GET {path}", seesEstimateCost, seesSalePrice, expectsSaleFromEstimate);
        return json.RootElement.Clone();
    }

    private static void CheckMarkers(JsonElement response, string description, bool seesEstimateCost, bool seesSalePrice,
        bool expectsSaleFromEstimate = false)
    {
        CheckMarker(EstimateCost, seesEstimateCost);
        CheckMarker(SalePrice, seesSalePrice);
        if (expectsSaleFromEstimate || !seesSalePrice)
            CheckMarker(SalePriceFromEstimate, expectsSaleFromEstimate);

        void CheckMarker(decimal marker, bool expectedToSee)
        {
            var found = HasMarker(response, marker);
            Assert.True(found == expectedToSee,
                $"{description}: метка {marker.ToString(CultureInfo.InvariantCulture)} " +
                (found ? "появилась в ответе." : "отсутствует в ответе."));
        }
    }

    private static bool HasSaleMarker(JsonElement value) => HasMarker(value, SalePrice) || HasMarker(value, SalePriceFromEstimate);

    private static bool HasMarker(JsonElement value, decimal marker) => value.ValueKind switch
    {
        JsonValueKind.Object => value.EnumerateObject().Any(property => HasMarker(property.Value, marker)),
        JsonValueKind.Array => value.EnumerateArray().Any(element => HasMarker(element, marker)),
        JsonValueKind.Number => value.TryGetDecimal(out var amount) && amount == marker,
        JsonValueKind.String => HasFormattedMarker(value.GetString()!, marker),
        _ => false,
    };

    private static bool HasFormattedMarker(string value, decimal marker) => Regex.IsMatch(value, FormattedMarkerPattern(marker));

    internal static string FormattedMarkerPattern(decimal marker)
    {
        var digits = marker.ToString("F2", CultureInfo.InvariantCulture).Split('.');
        var whole = Regex.Replace(digits[0], @"(?<=\d)(?=(?:\d{3})+$)", @"[\s,.\u00a0\u202f]?");
        return $@"(^|[^0-9]){whole}[.,]{digits[1]}0*([^0-9]|$)";
    }
}
