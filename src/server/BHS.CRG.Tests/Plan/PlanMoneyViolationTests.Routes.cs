using System.Net;
using System.Text.Json;
using BHS.CRG.Tests.Support;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Template;

namespace BHS.CRG.Tests.Plan;

public partial class PlanMoneyViolationTests
{
    // Здесь названы семейства ответов. Для маршрутов с двумя денежными частями права проверяются отдельно.
    private static readonly Dictionary<string, string[]> PlanGetResponses = new(StringComparer.Ordinal)
    {
        ["Себестоимость и исходные файлы с расценками"] =
        [
            "/api/plan/conjuncture/{id:guid}/file",
            "/api/plan/conjuncture/{id:guid}/items",
            "/api/plan/estimates",
            "/api/plan/estimates/{id:guid}",
            "/api/plan/estimates/{id:guid}/current-revision/preview",
            "/api/plan/imports/{id:guid}",
            "/api/plan/revisions/{id:guid}/materials",
            "/api/plan/revisions/{id:guid}/materials/occurrences",
            "/api/plan/revisions/{id:guid}/rows",
        ],
        ["Цена продажи и история КП"] =
        [
            "/api/plan/offers",
            "/api/plan/offers/{id:guid}/versions",
            "/api/plan/pricelist",
        ],
        ["Цена продажи и себестоимость по отдельным правам"] =
        [
            "/api/plan/offers/{id:guid}",
            "/api/plan/offers/{id:guid}/rebase-preview",
        ],
        ["Реквизиты сметы и приложений, объёмы, сопоставления, даты и графики"] =
        [
            "/api/plan/calendars/company/{year:int}",
            "/api/plan/calendars/constructions/{id:guid}",
            "/api/plan/calendars/constructions/{id:guid}/non-working-days",
            "/api/plan/constructions/{constructionId:guid}/position-progress/allocations/{key}",
            "/api/plan/estimates/{id:guid}/conjuncture",
            "/api/plan/estimates/{id:guid}/derivatives",
            "/api/plan/estimates/{id:guid}/volume-statements",
            "/api/plan/imports",
            "/api/plan/nomenclature",
            "/api/plan/rate-matches",
            "/api/plan/resource-matches",
            "/api/plan/revisions/{id:guid}/distribution",
            "/api/plan/revisions/{id:guid}/position-progress",
            "/api/plan/revisions/{id:guid}/resources/{resourceId:guid}/candidates",
            "/api/plan/revisions/{id:guid}/sections",
            "/api/plan/schedules",
            "/api/plan/schedules/{id:guid}",
            "/api/plan/schedules/{id:guid}/rebuild-preview",
            "/api/plan/unit-factor",
            "/api/plan/volume-statements/{id:guid}/file",
            "/api/plan/volume-statements/{id:guid}/lines",
        ],
    };

    private sealed record PlanReadFixtures(Guid Construction, Guid Estimate, Guid Revision, Guid Target, Guid Material,
        Guid Unit, Guid Schedule, Guid LinkedOffer, ImportedFiles Files);

    private delegate Task<JsonElement> PlanJsonRead(string path, bool allowed, bool cost, bool sale, bool expectsSaleFromEstimate = false);

    private static void AssertWalkedPlanRoutes(string seat, ISet<string> observed)
    {
        var actual = observed.Where(path => EndpointInventory.Matches(path, "/api/plan"));
        var missing = PlanGetResponses.Values.SelectMany(group => group).Where(template =>
        {
            var matcher = new TemplateMatcher(TemplateParser.Parse(template.TrimStart('/')), new RouteValueDictionary());
            return !actual.Any(path => matcher.TryMatch(new PathString(path), new RouteValueDictionary()));
        });
        Assert.True(!missing.Any(), $"{seat}: не проверены GET-маршруты {string.Join(", ", missing)}.");
    }

    private static async Task CheckRemainingPlanReadsAsync(HttpClient client, string seat, PlanReadFixtures data,
        bool readsEstimates, bool seesEstimateCost, bool readsSchedule, bool editsEstimates, bool editsOffersAndSchedules,
        PlanJsonRead readPlan, ISet<string> observed)
    {
        var root = $"/api/plan/estimates/{data.Estimate}";
        var analysis = $"/api/plan/conjuncture/{data.Files.Conjuncture}";
        var volumes = $"/api/plan/volume-statements/{data.Files.Volume}";
        foreach (var (path, id) in new[] { ($"{root}/conjuncture", data.Files.Conjuncture), ($"{root}/volume-statements", data.Files.Volume) })
        {
            var attachments = await readPlan(path, readsEstimates, false, false);
            if (readsEstimates) Assert.Equal(id, Assert.Single(attachments.EnumerateArray()).GetProperty("id").GetGuid());
        }

        var items = await readPlan($"{analysis}/items", readsEstimates, seesEstimateCost, false);
        var lines = await readPlan($"{volumes}/lines", readsEstimates, false, false);
        if (readsEstimates)
        {
            Assert.Equal(AttachmentWork, Assert.Single(items.GetProperty("items").EnumerateArray()).GetProperty("caption").GetString());
            Assert.Equal(AttachmentWork, Assert.Single(lines.GetProperty("lines").EnumerateArray()).GetProperty("caption").GetString());
        }
        await CheckDownloadAsync(client, seat, $"{analysis}/file", seesEstimateCost, data.Files.ConjunctureFile);
        observed.Add($"{analysis}/file");
        await CheckDownloadAsync(client, seat, $"{volumes}/file", readsEstimates, data.Files.VolumeFile);
        observed.Add($"{volumes}/file");

        var imports = await readPlan($"/api/plan/imports?constructionId={data.Construction}", editsEstimates, false, false);
        if (editsEstimates)
            Assert.Contains(imports.EnumerateArray(), item => item.GetProperty("id").GetGuid() == data.Files.Calculation);
        await readPlan($"/api/plan/imports/{data.Files.Calculation}", editsEstimates,
            editsEstimates && seesEstimateCost, false);
        await readPlan($"{root}/current-revision/preview?revisionId={data.Target}", editsEstimates,
            editsEstimates && seesEstimateCost, false);
        await readPlan("/api/plan/nomenclature", editsEstimates, false, false);
        await readPlan($"/api/plan/unit-factor?sourceUnit=м&unitId={data.Unit}", readsEstimates, false, false);
        await readPlan($"/api/plan/revisions/{data.Revision}/resources/{data.Material}/candidates", readsEstimates, false, false);
        var estimateProgress = await readPlan($"/api/plan/revisions/{data.Revision}/position-progress", readsEstimates, false, false);
        if (readsEstimates) Assert.Equal("not-connected", estimateProgress.GetProperty("state").GetString());
        await readPlan($"/api/plan/constructions/{data.Construction}/position-progress/allocations/{new string('A', 64)}",
            false, false, false);
        await readPlan(
            $"/api/plan/calendars/constructions/{data.Construction}/non-working-days?from=2026-11-29&to=2026-11-30",
            readsSchedule, false, false);
        await readPlan($"/api/plan/schedules/{data.Schedule}/rebuild-preview", editsOffersAndSchedules, false, false);

        var rebase = $"{Offers}/{data.LinkedOffer}/rebase-preview?revisionId={data.Target}";
        var preview = await readPlan(rebase, editsOffersAndSchedules, false, false, expectsSaleFromEstimate: editsOffersAndSchedules);
        if (editsOffersAndSchedules)
        {
            Assert.Equal(data.Target, preview.GetProperty("target").GetProperty("id").GetGuid());
            Assert.Contains(preview.GetProperty("hidden").EnumerateArray(), item =>
                item.GetProperty("permission").GetString() == BHS.CRG.Modules.Plan.PlanModule.EstimateCost);
        }
    }

    private static async Task CheckDownloadAsync(HttpClient client, string seat, string path, bool allowed, byte[] expected)
    {
        using var response = await client.GetAsync(path);
        Assert.True(response.StatusCode == (allowed ? HttpStatusCode.OK : HttpStatusCode.Forbidden),
            $"{seat}, GET {path}: {response.StatusCode}.");
        if (allowed) Assert.Equal(expected, await response.Content.ReadAsByteArrayAsync());
        else await CheckRefusedFileAsync(response, $"{seat}, GET {path}");
    }

    [Fact]
    public void Каждый_GET_маршрут_Plan_входит_в_перепись_денежных_ответов()
    {
        using var client = host.CreateClient();
        var routes = EndpointInventory.Routes(host.Services)
            .Where(endpoint => endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains("GET") == true)
            .Select(EndpointInventory.Route)
            .Where(path => EndpointInventory.Matches(path, "/api/plan"))
            .ToHashSet(StringComparer.Ordinal);
        var declared = PlanGetResponses.SelectMany(group => group.Value).ToArray();
        Assert.Equal(declared.Length, declared.Distinct(StringComparer.Ordinal).Count());
        var obsolete = PlanGetResponses.SelectMany(group => group.Value.Except(routes).Select(path => $"{path} ({group.Key})"));
        Assert.True(routes.SetEquals(declared),
            $"Маршруты без классификации: {string.Join(", ", routes.Except(declared).Order())}. " +
            $"Устаревшие маршруты: {string.Join(", ", obsolete.Order())}.");
    }
}
