using System.Xml.Linq;
using System.Text.Json.Nodes;
using BHS.CRG.Infrastructure.Onec;
using static BHS.CRG.Infrastructure.Onec.OnecNomenclatureReader.OptionalFieldState;

namespace BHS.CRG.Tests.Onec;

public sealed partial class OnecNomenclatureReaderTests
{
    private const string Projects = "Catalog_SyntheticProjects";
    private const string ItemType = "SyntheticItemType";
    private const string FullName = "SyntheticFullName";
    private const string InternationalName = "SyntheticInternationalName";
    private static readonly UnfODataProfile.Publication SyntheticPublication =
        new(Projects, ItemType, "Запас", "ВидРабот", [FullName, InternationalName]);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Checks_projects_independently_of_item_type_availability(bool publishItemType)
    {
        using var remote = PublicationStub(publishItemType);
        var result = await new OnecNomenclatureReader(remote).CheckConnectionAsync(
            Connection(), SyntheticPublication, default);

        Assert.True(Assert.Single(result, check => check.Direction == "projects").SampleRead);
        Assert.All(remote.Requests.Where(request => request.Path.StartsWith(Projects, StringComparison.Ordinal)),
            request => Assert.DoesNotContain("Parent_Key", request.Query["$select"].ToString()));
        Assert.Equal(2, remote.Requests.Count(request => request.Path.StartsWith(Projects, StringComparison.Ordinal)));
        Assert.All(result.Where(check => check.Direction is "stock" or "work-types"),
            check => Assert.Equal(publishItemType ? null : "incompatible-metadata", check.Error));
        Assert.Equal(publishItemType ? 2 : 0, remote.Requests.Count(request => request.Path == Nomenclature));
    }

    [Fact]
    public async Task Projects_can_reference_parent_projects_without_folders()
    {
        using var remote = PublicationStub(true, publishProjectParents: true);
        var result = await new OnecNomenclatureReader(remote).CheckConnectionAsync(
            Connection(), SyntheticPublication, default);

        Assert.True(Assert.Single(result, check => check.Direction == "projects").SampleRead);
        Assert.All(remote.Requests.Where(request => request.Path.StartsWith(Projects, StringComparison.Ordinal)),
            request =>
            {
                var projection = request.Query["$select"].ToString();
                Assert.Contains("Parent_Key", projection);
                Assert.DoesNotContain("IsFolder", projection);
            });
    }

    [Theory]
    [InlineData("ВидРабот", null)]
    [InlineData("Работа", "invalid-selection")]
    public async Task Checks_exact_work_type_even_if_source_returns_wrong_row(string returnedValue, string? error)
    {
        using var remote = PublicationStub(true, returnedWorkType: returnedValue);
        var result = await new OnecNomenclatureReader(remote).CheckConnectionAsync(
            Connection(), SyntheticPublication, default);

        var work = Assert.Single(result, check => check.Direction == "work-types");
        Assert.Equal(error, work.Error);
        Assert.Equal(error is null, work.SampleRead);
        Assert.True(Assert.Single(result, check => check.Direction == "stock").SampleRead);
        Assert.Equal(
            [$"IsFolder eq false and {ItemType} eq 'Запас'", $"IsFolder eq false and {ItemType} eq 'ВидРабот'"],
            remote.Requests.Where(request => request.Path == Nomenclature)
                .Select(request => request.Query["$filter"].ToString()).ToArray());
    }

    [Fact]
    public async Task Connection_check_accepts_slow_valid_responses_across_directions()
    {
        using var remote = PublicationStub(true, responseDelay: TimeSpan.FromSeconds(2));
        var result = await new OnecNomenclatureReader(remote).CheckConnectionAsync(
            Connection(), SyntheticPublication, default);

        Assert.All(result, check =>
        {
            Assert.Null(check.Error);
            Assert.True(check.SampleRead);
        });
        Assert.Equal(10, remote.Requests.Count);
    }

    [Fact]
    public async Task Missing_article_only_blocks_stock()
    {
        using var remote = PublicationStub(true, publishArticle: false);
        var result = await new OnecNomenclatureReader(remote).CheckConnectionAsync(
            Connection(), SyntheticPublication, default);

        Assert.Equal("incompatible-metadata", Assert.Single(result, check => check.Direction == "stock").Error);
        Assert.True(Assert.Single(result, check => check.Direction == "work-types").SampleRead);
        Assert.All(remote.Requests.Where(request => request.Path.StartsWith(Nomenclature, StringComparison.Ordinal)),
            request => Assert.DoesNotContain(UnfODataProfile.Article, request.Query["$select"].ToString()));
    }

    [Theory]
    [InlineData("", "Empty")]
    [InlineData(null, "Missing")]
    [InlineData("Длинное имя", "Present")]
    public async Task Distinguishes_unavailable_optional_field_from_returned_values(string? value, string expected)
    {
        using var remote = PublicationStub(true, unitFullName: value);
        var result = await new OnecNomenclatureReader(remote).CheckConnectionAsync(
            Connection(), SyntheticPublication, default);

        var unit = Assert.Single(result, check => check.Direction == "units");
        Assert.Equal(expected, unit.OptionalFields[FullName].ToString());
        Assert.Equal(Unavailable, unit.OptionalFields[InternationalName]);
        Assert.All(remote.Requests.Where(request => request.Path.StartsWith(Units, StringComparison.Ordinal)),
            request => Assert.DoesNotContain(InternationalName, request.Query["$select"].ToString()));
    }

    [Fact]
    public async Task Empty_units_preserve_optional_metadata_availability()
    {
        using var remote = PublicationStub(true, emptyUnits: true);
        var result = await new OnecNomenclatureReader(remote).CheckConnectionAsync(
            Connection(), SyntheticPublication, default);
        var unit = Assert.Single(result, check => check.Direction == "units");
        Assert.False(unit.SampleRead);
        Assert.Equal(Unsampled, unit.OptionalFields[FullName]);
        Assert.Equal(Unavailable, unit.OptionalFields[InternationalName]);
    }

    [Fact]
    public async Task Failed_direction_does_not_expose_source_response_or_credentials()
    {
        using var remote = new OnecStub(request => request.Path == "$metadata"
            ? Xml(PublicationMetadata(true))
            : Json("""{"value":[{"secret":"synthetic-secret","address":"https://synthetic.invalid/"}]}"""));
        var result = await new OnecNomenclatureReader(remote).CheckConnectionAsync(
            Connection(), SyntheticPublication, default);

        Assert.Equal(4, result.Count);
        Assert.All(result, check =>
        {
            Assert.Equal("invalid-selection", check.Error);
            Assert.False(check.SampleRead);
            Assert.Empty(check.OptionalFields);
        });
    }

    private static OnecStub PublicationStub(bool publishItemType, string returnedWorkType = "ВидРабот",
        string? unitFullName = null, bool publishArticle = true, bool publishProjectParents = false,
        bool emptyUnits = false, TimeSpan? responseDelay = null)
    {
        var stock = Row("11000000-0000-4000-8000-000000000001");
        var work = Row("12000000-0000-4000-8000-000000000001");
        foreach (var row in new[] { stock, work })
        {
            row["IsFolder"] = false;
            row["DataVersion"] = "SYN";
            foreach (var key in new[] { "Parent_Key", UnfODataProfile.UnitKey, UnfODataProfile.CategoryKey })
                row[key] = null;
        }
        stock[UnfODataProfile.Article] = "";
        stock[ItemType] = "Запас";
        work[ItemType] = returnedWorkType;
        var project = Row("40000000-0000-4000-8000-000000000001");
        if (publishProjectParents)
            project["Parent_Key"] = null;
        var unit = Row(UnitKey);
        if (unitFullName is not null)
            unit[FullName] = unitFullName;

        return new OnecStub(request => request.Path switch
        {
            "$metadata" => Xml(PublicationMetadata(publishItemType, publishArticle, publishProjectParents)),
            Projects => Page(project),
            Units => emptyUnits ? Json(Empty) : Page(unit),
            Categories => Json(Empty),
            Nomenclature => Page(request.Query["$filter"].ToString().Contains("Запас", StringComparison.Ordinal)
                ? stock : work),
            _ when request.Path == KeyPath(Projects, project) => Json(project.ToJsonString()),
            _ when request.Path == KeyPath(Units, unit) => Json(unit.ToJsonString()),
            _ when request.Path == KeyPath(Nomenclature, stock) => Json(stock.ToJsonString()),
            _ when request.Path == KeyPath(Nomenclature, work) => Json(work.ToJsonString()),
            _ => null
        }, responseDelay);
    }

    private static JsonObject Row(string key) => new()
    {
        ["Ref_Key"] = key, ["Code"] = "SYN", ["Description"] = "Синтетическая запись", ["DeletionMark"] = false
    };

    private static string KeyPath(string set, JsonObject row) => $"{set}(guid'{row["Ref_Key"]}')";

    private static HttpResponseMessage Page(JsonObject row) =>
        Json($$"""{"value":[{{row.ToJsonString()}}]}""");

    private static string PublicationMetadata(bool publishItemType, bool publishArticle = true,
        bool publishProjectParents = false)
    {
        var document = XDocument.Parse(Fixture("metadata.xml"));
        XNamespace edm = "http://schemas.microsoft.com/ado/2009/11/edm";
        var types = document.Descendants(edm + "EntityType").ToDictionary(e => (string)e.Attribute("Name")!);
        var projects = new XElement(types[Units]);
        projects.SetAttributeValue("Name", Projects);
        types[Units].AddAfterSelf(projects);
        if (publishProjectParents)
        {
            projects.Add(new XElement(edm + "Property", new XAttribute("Name", "Parent_Key"),
                new XAttribute("Type", "Edm.Guid")));
            projects.Add(new XElement(edm + "NavigationProperty", new XAttribute("Name", "Parent"),
                new XAttribute("Relationship", "StandardODATA.SyntheticProjects_Parent"),
                new XAttribute("FromRole", "Begin"), new XAttribute("ToRole", "End")));
            projects.Parent!.Add(new XElement(edm + "Association", new XAttribute("Name", "SyntheticProjects_Parent"),
                new XElement(edm + "End", new XAttribute("Role", "Begin"),
                    new XAttribute("Type", $"StandardODATA.{Projects}")),
                new XElement(edm + "End", new XAttribute("Role", "End"),
                    new XAttribute("Type", $"StandardODATA.{Projects}"))));
        }
        types[Units].Add(new XElement(edm + "Property", new XAttribute("Name", FullName),
            new XAttribute("Type", "Edm.String")));
        if (publishItemType)
            types[Nomenclature].Add(new XElement(edm + "Property", new XAttribute("Name", ItemType),
                new XAttribute("Type", "Edm.String")));
        if (!publishArticle)
            types[Nomenclature].Elements(edm + "Property")
                .Single(property => (string?)property.Attribute("Name") == UnfODataProfile.Article).Remove();
        document.Descendants(edm + "EntityContainer").Single().Add(
            new XElement(edm + "EntitySet", new XAttribute("Name", Projects),
                new XAttribute("EntityType", $"StandardODATA.{Projects}")));
        return document.ToString();
    }
}
