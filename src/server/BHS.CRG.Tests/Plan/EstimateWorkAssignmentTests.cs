using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using BHS.CRG.Modules.Access;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.Objects;
using BHS.CRG.Modules.Exchange;
using BHS.CRG.Modules.Plan;
using BHS.CRG.Modules.Plan.Data;
using BHS.CRG.Tests.Integration;
using BHS.CRG.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using static BHS.CRG.Tests.Plan.OfferDerivativeScenario;
using static BHS.CRG.Tests.Plan.ScheduleScenario;

namespace BHS.CRG.Tests.Plan;

[Collection(PlanOnlyCollection.Name)]
public sealed class EstimateWorkAssignmentTests(PlanOnlyHost host)
{
    [Fact]
    public async Task Назначения_дают_два_объёма_но_одну_сметную_стоимость_и_норму()
    {
        var scene = await CreateAsync(host);
        var classifier = await EstimateSeed.ClassifierAsync(host);
        var bolts = await BoltsAsync(classifier);
        var revision = await scene.RevisionAsync(new EstimateRowDraft("Металлоконструкции",
            RateCode: RateMatchFlow.UniqueCode(), LsrSectionCode: "1", SourceVolume: 0.7m, SourceUnit: "т",
            Total: 700m, Materials: [new("Профиль", 4m, SourceUnit: "м", NomenclatureId: classifier.Nomenclature)],
            Labor: [10.5m]));
        var rowId = Id(Assert.Single(await RateMatchFlow.RowsAsync(scene.Editor, revision)));
        var version = await RateMatchFlow.VersionAsync(scene.Editor, scene.Estimate, revision);
        var choices = new[]
        {
            new { workTypeId = classifier.WorkType, unitId = classifier.Unit, isPrimary = true, mode = "explicit", volume = (decimal?)42m, factor = (decimal?)null },
            new { workTypeId = bolts, unitId = classifier.Piece, isPrimary = false, mode = "factor", volume = (decimal?)null, factor = (decimal?)20m },
        };
        async Task<HttpStatusCode> MatchStatusAsync(object body, string? seen, HttpClient? client = null)
        {
            using var reply = await (client ?? scene.Editor).SendAsync(RateMatchFlow.MatchRow(revision, rowId, seen, body));
            return reply.StatusCode;
        }

        Assert.Equal(HttpStatusCode.BadRequest, await MatchStatusAsync(new { assignments = choices }, null));
        using var reader = await GrantedSignIn.WithPermissionsAsync(host, PlanModule.EstimateRead);
        Assert.Equal(HttpStatusCode.Forbidden, await MatchStatusAsync(new { assignments = choices }, version, reader));
        foreach (var invalid in new[]
        {
            choices.Select(x => x with { isPrimary = true }).ToArray(),
            [choices[0] with { volume = -1m }, choices[1]],
            [choices[0] with { unitId = classifier.Nomenclature }, choices[1]],
            [choices[0] with { unitId = classifier.Piece }, choices[1]],
        })
            Assert.Equal(HttpStatusCode.BadRequest, await MatchStatusAsync(new { assignments = invalid }, version));

        var skipped = await ReadAsync(scene.Editor.SendAsync(RateMatchFlow.MatchSection(revision, version,
            new { lsrSectionCode = "1", assignments = choices, sourceUnit = "т" })));
        Assert.Equal(0, skipped.GetProperty("matched").GetInt32());
        Assert.Equal("explicitRequired", Assert.Single(skipped.GetProperty("skipped").EnumerateArray()).GetProperty("reason").GetString());
        Assert.Equal(version, Version(skipped));

        var reply = await ReadAsync(scene.Editor.SendAsync(RateMatchFlow.MatchRow(revision, rowId, version,
            new { assignments = choices, remember = false })));
        var row = reply.GetProperty("row");
        Assert.Equal(0.7m, row.GetProperty("sourceVolume").GetDecimal());
        var mapped = row.GetProperty("assignments").EnumerateArray().ToArray();
        Assert.Equal([42m, 14m], mapped.Select(x => x.GetProperty("volume").GetDecimal()));
        var primary = mapped[0].GetProperty("planItemId").GetGuid();
        var secondary = mapped[1].GetProperty("planItemId").GetGuid();
        Assert.Equal(HttpStatusCode.Conflict, await MatchStatusAsync(new { assignments = choices }, version));
        var swapped = new[] { choices[0] with { isPrimary = false }, choices[1] with { isPrimary = true } };
        var changed = await ReadAsync(scene.Editor.SendAsync(RateMatchFlow.MatchRow(revision, rowId, Version(reply),
            new { assignments = swapped, remember = false })));
        Assert.Equal(bolts, changed.GetProperty("row").GetProperty("workTypeId").GetGuid());
        Assert.Equal(mapped.Select(Id).Order(),
            changed.GetProperty("row").GetProperty("assignments").EnumerateArray().Select(Id).Order());
        await ReadAsync(scene.Editor.SendAsync(RateMatchFlow.MatchRow(revision, rowId, Version(changed),
            new { assignments = choices, remember = false })));

        await DistributionFlow.LinesAsync(scene.Editor, revision,
            DistributionFlow.Line(rowId, "row", (scene.Site.Section, 0.35m)));
        var schedule = await scene.BuildAsync(revision);
        var works = Works(schedule);
        var inSection = works.Where(x => GuidOrNull(x, "sectionId") == scene.Site.Section).ToArray();
        Assert.Equal([7m, 21m], inSection.Select(x => x.GetProperty("volume").GetDecimal()).Order());
        Assert.Equal(2, works.Select(x => x.GetProperty("sourceAssignmentId").GetGuid()).Distinct().Count());
        var preview = await ReadAsync(scene.Editor.GetAsync($"{ScheduleUrl(schedule)}/rebuild-preview"));
        Assert.Empty(preview.GetProperty("added").EnumerateArray());
        Assert.Empty(preview.GetProperty("removed").EnumerateArray());

        var afterFreeze = await RateMatchFlow.VersionAsync(scene.Editor, scene.Estimate, revision);
        Assert.Equal(HttpStatusCode.Conflict, await MatchStatusAsync(new { assignments = swapped }, afterFreeze));

        using var offerEditor = await GrantedSignIn.WithPermissionsAsync(host, PlanModule.OfferRead, PlanModule.OfferEdit);
        var offer = await new OfferDerivativeScenario(host, scene.Site, scene.Estimate, offerEditor).CreateAsync(revision);
        var offerLine = Assert.Single(offer.GetProperty("lines").EnumerateArray());
        Assert.Equal(0.7m, offerLine.GetProperty("volume").GetDecimal());
        Assert.Equal("т", offerLine.GetProperty("unit").GetString());
        Assert.Equal(840m, offerLine.GetProperty("amount").GetDecimal());

        var whole = await PlanAsync(new(scene.Site.Construction));
        Assert.Equal([14m, 42m], Shown(whole.Volumes).Items.Select(x => x.Volume).Order());
        var cost = Assert.Single(Shown(whole.Cost));
        Assert.Equal((primary, 700m), (cost.PlanItemId!.Value, cost.Total!.Value));
        Assert.Equal(primary, Assert.Single(Shown(whole.Materials).Lines).PlanItemId);
        Assert.Equal(0.25m, Assert.Single(Shown(whole.Labor)).HoursPerUnit);
        var selected = await PlanAsync(new(scene.Site.Construction, SectionId: scene.Site.Section, PlanItemIds: [secondary]));
        Assert.Equal(7m, Assert.Single(Shown(selected.Volumes).Items).Volume);
        Assert.Empty(Shown(selected.Cost));
        Assert.Empty(Shown(selected.Materials).Lines);
    }

    [Fact]
    public async Task Запомненный_набор_подставляет_новый_коэффициент_и_просит_явный_объём()
    {
        var classifier = await EstimateSeed.ClassifierAsync(host);
        var bolts = await BoltsAsync(classifier);
        var site = await EstimateSeed.SiteAsync(host);
        using var editor = await EstimateImportFlow.EditorAsync(host);
        var code = RateMatchFlow.UniqueCode();
        var (estimate, first) = await RateMatchFlow.ImportAsync(editor, site.Construction, RateMatchFlow.Sample(code));
        var row = await RateMatchFlow.RowAsync(editor, first, code);
        var choices = new object[]
        {
            new { workTypeId = classifier.WorkType, unitId = classifier.Unit, isPrimary = true, mode = "explicit", volume = 42m },
            new { workTypeId = bolts, unitId = classifier.Piece, isPrimary = false, mode = "factor", factor = 20m },
        };
        await ReadAsync(editor.SendAsync(RateMatchFlow.MatchRow(first, Id(row),
            await RateMatchFlow.VersionAsync(editor, estimate, first), new { assignments = choices })));
        var file = XDocument.Parse(GrandSmetaSamples.Cp1251.GetString(RateMatchFlow.Sample(code)));
        var position = Assert.Single(file.Descendants(), x => (string?)x.Attribute("Code") == code);
        const decimal newQuantity = 2m;
        position.Element("Quantity")!.SetAttributeValue("Result", newQuantity);
        var (secondEstimate, second) = await RateMatchFlow.ImportAsync(editor, site.Construction,
            Encoding.UTF8.GetBytes(file.ToString(SaveOptions.DisableFormatting)));
        var proposed = await RateMatchFlow.RowAsync(editor, second, code);
        Assert.Contains("explicit-required", RateMatchFlow.Marks(proposed));
        Assert.Equal(JsonValueKind.Null, proposed.GetProperty("planItemId").ValueKind);
        var assignments = proposed.GetProperty("assignments").EnumerateArray().ToArray();
        Assert.Equal(2, assignments.Length);
        Assert.Equal(JsonValueKind.Null, assignments[0].GetProperty("volume").ValueKind);
        Assert.Equal(newQuantity, proposed.GetProperty("sourceVolume").GetDecimal());
        Assert.Equal(newQuantity * 20m, assignments[1].GetProperty("volume").GetDecimal());
        var (_, changed) = await RateMatchFlow.ImportAsync(editor, site.Construction, RateMatchFlow.Sample(code, "10 шт"));
        Assert.Equal(["unmatched", "unit-changed"], RateMatchFlow.Marks(await RateMatchFlow.RowAsync(editor, changed, code)));

        await DistributionFlow.FreezeAsync(host, second);
        var frozenVersion = await RateMatchFlow.VersionAsync(editor, secondEstimate, second);
        foreach (var modification in new object[]
        {
            new { clear = true },
            new { assignments = new[] {
                new { workTypeId = classifier.WorkType, isPrimary = false, mode = "explicit", volume = (decimal?)42, factor = (decimal?)null },
                new { workTypeId = bolts, isPrimary = true, mode = "factor", volume = (decimal?)null, factor = (decimal?)20 },
            } },
        })
        {
            using var refused = await editor.SendAsync(RateMatchFlow.MatchRow(second, Id(proposed), frozenVersion, modification));
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        }
        using (var refused = await editor.SendAsync(RateMatchFlow.With(HttpMethod.Post,
            $"/api/plan/revisions/{second}/lines/match", frozenVersion,
            new { lineIds = new[] { Id(proposed) }, workTypeId = classifier.WorkType, factor = 1m })))
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);

        var completed = await ReadAsync(editor.SendAsync(RateMatchFlow.MatchRow(second, Id(proposed), frozenVersion,
            new { assignments = choices, remember = false })));
        Assert.Equal(42m, completed.GetProperty("row").GetProperty("volume").GetDecimal());

        using (var scope = host.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IRecordArchive>().SetAsync(bolts, archived: true);
        var preview = await EstimateImportFlow.OutcomeAsync(editor, await EstimateImportFlow.UploadAsync(editor,
            EstimateImportFlow.Form(RateMatchFlow.Sample(code), "Data.xml", site.Construction, newName: "Архивный вид")));
        var mark = Assert.Single(preview.GetProperty("marks").EnumerateArray(), x => x.GetProperty("code").GetString() == "assignmentTemplates");
        Assert.Contains("нужен явный объём: 0", mark.GetProperty("text").GetString());
        Assert.Contains("вид или единица недоступны: 1", mark.GetProperty("text").GetString());
        var commit = await ReadAsync(editor.SendAsync(EstimateImportFlow.Commit(Id(preview), Version(preview))), HttpStatusCode.Created);
        var unassigned = await RateMatchFlow.RowAsync(editor, commit.GetProperty("revisionId").GetGuid(), code);
        Assert.Empty(unassigned.GetProperty("assignments").EnumerateArray());
    }

    [Fact]
    public async Task Явный_объём_делится_между_разделами_одинаково_в_форме_графике_и_плане()
    {
        var scene = await CreateAsync(host);
        var classifier = await EstimateSeed.ClassifierAsync(host);
        var revision = await scene.RevisionAsync(new EstimateRowDraft("Профиль", SourceVolume: 2m, SourceUnit: "т"));
        var row = Id(Assert.Single(await RateMatchFlow.RowsAsync(scene.Editor, revision)));
        const decimal volume = 10.000003m;
        var matched = await ReadAsync(scene.Editor.SendAsync(RateMatchFlow.MatchRow(revision, row,
            await RateMatchFlow.VersionAsync(scene.Editor, scene.Estimate, revision),
            new { assignments = new[] { new { workTypeId = classifier.WorkType, isPrimary = true, mode = "explicit", volume } } })));
        var item = matched.GetProperty("row").GetProperty("planItemId").GetGuid();
        await DistributionFlow.LinesAsync(scene.Editor, revision, DistributionFlow.Line(row, "row", (scene.Site.Section, 1m)));
        var split = DistributionFlow.LineOf(await DistributionFlow.GetAsync(scene.Editor, revision), row);
        var part = Assert.Single(split.GetProperty("parts").EnumerateArray()).GetProperty("quantity").GetProperty("plan").GetDecimal();
        var rest = split.GetProperty("rest").GetProperty("plan").GetDecimal();
        Assert.Equal(5.000002m, part);
        Assert.Equal(volume, part + rest);
        var works = Works(await scene.BuildAsync(revision));
        Assert.Equal(part, Assert.Single(works, x => GuidOrNull(x, "sectionId") == scene.Site.Section).GetProperty("volume").GetDecimal());
        Assert.Equal(rest, Assert.Single(works, x => GuidOrNull(x, "sectionId") is null).GetProperty("volume").GetDecimal());
        var plan = await PlanAsync(new(scene.Site.Construction, SectionId: scene.Site.Section, PlanItemIds: [item]));
        Assert.Equal(part, Assert.Single(Shown(plan.Volumes).Items).Volume);
    }

    private async Task<Guid> BoltsAsync(EstimateSeed.Classifier classifier)
    {
        using var scope = host.Services.CreateScope();
        var unit = await scope.ServiceProvider.GetRequiredService<IDomainObjectRepository>().GetByIdAsync(classifier.Piece);
        return (await new WorkTypeSeed(host).RecordAsync(classifier.WorkTypeClass, "Анкерные болты",
            WorkTypeSeed.WorkTypeData($"АНК-{Guid.NewGuid():N}", "Анкерные болты", unit!))).Id;
    }

    private async Task<PlannedWorksAnswer> PlanAsync(PlannedWorksQuery query)
    {
        using var scope = host.Services.CreateScope();
        var provider = Assert.IsType<ModuleContractAnswer<IPlannedWorks>.Connected>(
            scope.ServiceProvider.GetRequiredService<IModuleContracts>().Get<IPlannedWorks>()).Contract;
        var reader = ModuleReader.Of(Guid.NewGuid(), "Пробный Читатель",
            [PlanModule.EstimateRead, PlanModule.EstimateCost, PlanModule.LaborRead, PlanModule.ModuleCode]);
        return Shown(await provider.ReadAsync(reader, query));
    }

    private static T Shown<T>(ContractAnswer<T> answer) => Assert.IsType<ContractAnswer<T>.Shown>(answer).Value;
}
