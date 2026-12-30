using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Api.Modules;
using BHS.CRG.Application.Documents;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Objects;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

[Collection("Integration")]
public sealed partial class UnitCatalogWriteTests(IntegrationTestFixture fixture)
{
    private const string Common = "/api/common-data";
    private const string Types = "/api/document-types";
    private const string EmptySchema = """{"fields":[]}""";
    private const string Extra = "СтарыйРеквизит";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SystemAndPreviousUnitFamiliesRequireSubjectPermission(bool previous)
    {
        await fixture.ResetDatabaseAsync();
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await scope.ServiceProvider.ProjectModuleTypesAsync();
        var root = await db.DocumentTypes.SingleAsync(type => type.Code == CoreRecordTypes.UnitCode);
        var legacy = Type(CoreRecordTypes.UnitCode.ToLowerInvariant());
        var child = Type("UnitSubtype", (previous ? legacy : root).Id);
        var custom = Type("CustomDirectory");
        var unit = Card(child.Id);
        var ordinary = Card(custom.Id);
        db.AddRange(legacy, child, custom, unit, ordinary, Card(root.Id), Card(legacy.Id));
        await db.SaveChangesAsync();

        string[] rights = [CorePermissions.CatalogRead, CorePermissions.CatalogEdit, CorePermissions.TypesRead];
        using var edit = await GrantedSignIn.WithPermissionsAsync(fixture, rights);
        using var allowed = await GrantedSignIn.WithPermissionsAsync(fixture, [.. rights, CorePermissions.UnitsEdit]);
        using var subjectOnly = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.UnitsEdit);
        var restrictedTypes = new[] { root.Id, legacy.Id, child.Id };
        await AssertOffersAsync(edit, restrictedTypes, custom.Id, offered: false);
        await AssertOffersAsync(allowed, restrictedTypes, custom.Id, offered: true);

        foreach (var type in restrictedTypes)
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await CreateAsync(edit, type)).StatusCode);
            using var created = await CreateAsync(allowed, type);
            created.EnsureSuccessStatusCode();
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await CreateAsync(subjectOnly, child.Id)).StatusCode);
        (await CreateAsync(edit, custom.Id)).EnsureSuccessStatusCode();
        (await UpdateAsync(edit, ordinary.Id)).EnsureSuccessStatusCode();

        Assert.Equal(HttpStatusCode.Forbidden, (await UpdateAsync(edit, unit.Id)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await edit.PostAsync($"{Common}/{unit.Id}/archive", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await edit.DeleteAsync($"{Common}/{unit.Id}")).StatusCode);
        var unchanged = await db.DomainObjects.AsNoTracking().SingleAsync(row => row.Id == unit.Id);
        Assert.Equal(unit.DisplayName, unchanged.DisplayName);
        Assert.Null(unchanged.ArchivedAt);

        (await UpdateAsync(allowed, unit.Id)).EnsureSuccessStatusCode();
        (await allowed.PostAsync($"{Common}/{unit.Id}/archive", null)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Forbidden, (await edit.PostAsync($"{Common}/{unit.Id}/unarchive", null)).StatusCode);
        Assert.NotNull((await db.DomainObjects.AsNoTracking().SingleAsync(row => row.Id == unit.Id)).ArchivedAt);
        (await allowed.PostAsync($"{Common}/{unit.Id}/unarchive", null)).EnsureSuccessStatusCode();
        Assert.Null((await db.DomainObjects.AsNoTracking().SingleAsync(row => row.Id == unit.Id)).ArchivedAt);
        Assert.Equal(HttpStatusCode.NoContent, (await allowed.DeleteAsync($"{Common}/{unit.Id}")).StatusCode);
        Assert.False(await db.DomainObjects.AnyAsync(row => row.Id == unit.Id));
        Assert.Equal(HttpStatusCode.NoContent, (await edit.DeleteAsync($"{Common}/{ordinary.Id}")).StatusCode);
    }

    private static async Task AssertOffersAsync(HttpClient client, Guid[] units, Guid custom, bool offered)
    {
        var catalog = await client.GetFromJsonAsync<JsonElement>(Common + "/system-catalog");
        var choices = catalog.GetProperty("createTypeIds").EnumerateArray().Select(item => item.GetGuid()).ToHashSet();
        var editors = catalog.GetProperty("types").EnumerateArray().ToDictionary(item => item.GetProperty("id").GetGuid());
        string[] actions = ["editEditor", "deleteEditor", "archiveEditor", "unarchiveEditor"];
        foreach (var unit in units)
        {
            Assert.Equal(offered, choices.Contains(unit));
            Assert.All(actions, action => Assert.Equal(offered ? "default" : null, editors[unit].GetProperty(action).GetString()));
        }
        Assert.Contains(custom, choices);
        Assert.All(actions, action => Assert.Equal("default", editors[custom].GetProperty(action).GetString()));
    }

    private static Task<HttpResponseMessage> CreateAsync(HttpClient client, Guid type) =>
        client.PostAsJsonAsync(Common, new { displayName = "Новая карточка", compositeTypeId = type, scope = "System", data = "{}" });

    private static async Task<HttpResponseMessage> UpdateAsync(HttpClient client, Guid id)
    {
        var current = await client.GetFromJsonAsync<JsonElement>($"{Common}/{id}");
        using var put = new HttpRequestMessage(HttpMethod.Put, $"{Common}/{id}")
        {
            Content = JsonContent.Create(new { displayName = "Новое название", data = "{}" }),
        };
        put.Headers.TryAddWithoutValidation("If-Match", current.GetProperty("version").GetString());
        return await client.SendAsync(put);
    }

    private static DocumentType Type(string code, Guid? parent = null, string schema = EmptySchema,
        SchemaEditLevel level = SchemaEditLevel.Open) =>
        DocumentType.Create(code, code, DocumentTypeKind.Composite, parent, JsonDocument.Parse(schema),
            TypeOwner.Core, TypeVisibility.Shared, editLevel: level);

    private static DomainObject Card(Guid type, string data = "{}") =>
        DomainObject.Create(type, "Исходная карточка", JsonDocument.Parse(data), CatalogScope.System, null);
}
