using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Application.Documents;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.DataSets;
using BHS.CRG.Domain.Objects;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public partial class EmployeeDirectoryTests
{
    [Theory]
    [InlineData("ОбычныйКлюч", "УчётнаяЗапись", true)]
    [InlineData("ОбычныйКлюч", "УчётнаяЗапись", false)]
    [InlineData("ТабельныйНомер", "НовыйКлюч", true)]
    public async Task SchemaUpdate_RejectsKeyConflictWithProtectedDescendantBeforeSave(string oldKey, string newKey,
        bool includeRename)
    {
        var employee = await EmployeeTypeAsync();
        var personId = employee.ParentId!.Value;
        using (var seed = fixture.Services.CreateScope())
        {
            var db = seed.ServiceProvider.GetRequiredService<AppDbContext>();
            var person = await db.DocumentTypes.SingleAsync(type => type.Id == personId);
            person.UpdateSchema(JsonDocument.Parse(SchemaWithKey(oldKey)));
            await db.SaveChangesAsync();
        }

        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesRead, CorePermissions.TypesEdit);
        var url = $"/api/document-types/{personId}";
        using var refused = includeRename
            ? await editor.PutAsJsonAsync(url + "/schema", new
            {
                schema = SchemaWithKey(newKey), fieldKeyRenames = new[] { new FieldKeyRename(oldKey, newKey) },
            })
            : await editor.PutAsJsonAsync(url + "/schema", new { schema = SchemaWithKey(newKey) });
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("Сотрудник", (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        var saved = await editor.GetFromJsonAsync<JsonElement>(url);
        Assert.Equal(oldKey, saved.GetProperty("schema").GetProperty("fields")[0].GetProperty("key").GetString());

        static string SchemaWithKey(string key) =>
            JsonSerializer.Serialize(new { fields = new[] { new { key, title = "Реквизит", type = "string" } } });
    }

    [Fact]
    public async Task FieldKeyMigration_UsesLiteralPropertyWithoutChangingProtectedField()
    {
        var employee = await EmployeeTypeAsync();
        using var data = JsonDocument.Parse("""{"ТабельныйНомер":"С-02",".ТабельныйНомер":"Старый реквизит"}""");
        var worker = DomainObject.Create(employee.Id, "Сотрудник", data, CatalogScope.System, null);
        using (var seed = fixture.Services.CreateScope())
        {
            var db = seed.ServiceProvider.GetRequiredService<AppDbContext>();
            db.DomainObjects.Add(worker);
            await db.SaveChangesAsync();
        }

        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesEdit);
        using var response = await editor.PostAsJsonAsync($"/api/document-types/{employee.ParentId}/migrate-field-key",
            new { oldKey = ".ТабельныйНомер", newKey = "ДругойРеквизит" });
        response.EnsureSuccessStatusCode();
        Assert.Equal(1, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("migrated").GetInt32());

        using var verification = fixture.Services.CreateScope();
        var stored = verification.ServiceProvider.GetRequiredService<AppDbContext>();
        var record = await stored.DomainObjects.SingleAsync(row => row.Id == worker.Id);
        Assert.Equal("С-02", record.Data.RootElement.GetProperty("ТабельныйНомер").GetString());
        Assert.Equal("Старый реквизит", record.Data.RootElement.GetProperty("ДругойРеквизит").GetString());
        Assert.False(record.Data.RootElement.TryGetProperty(".ТабельныйНомер", out _));
    }

    [Theory]
    [InlineData("ТабельныйНомер", "НовыйКлюч")]
    [InlineData("СтарыйКлюч", "УчётнаяЗапись")]
    public async Task FieldKeyMigration_RejectsProtectedDescendantBeforeAnyWrite(string oldKey, string newKey)
    {
        var employee = await EmployeeTypeAsync();
        var personId = employee.ParentId!.Value;
        using var parentData = JsonDocument.Parse("""{"ТабельныйНомер":"Л-01","СтарыйКлюч":"Персона","ПрежнееИмя":"Лицо"}""");
        using var childData = JsonDocument.Parse("""{"ТабельныйНомер":"С-02","СтарыйКлюч":"Сотрудник","ПрежнееИмя":"Работник"}""");
        var person = DomainObject.Create(personId, "Персона", parentData, CatalogScope.System, null);
        var worker = DomainObject.Create(employee.Id, "Сотрудник", childData, CatalogScope.System, null);
        var mapping = JsonSerializer.Serialize(new Dictionary<string, string> { [oldKey] = "A", ["ПрежнееИмя"] = "B" });
        var template = DataSetBindingTemplate.Create(employee.Id, "Импорт сотрудника", null, mapping);
        using (var seed = fixture.Services.CreateScope())
        {
            var db = seed.ServiceProvider.GetRequiredService<AppDbContext>();
            var parentType = await db.DocumentTypes.SingleAsync(type => type.Id == personId);
            parentType.UpdateSchema(JsonDocument.Parse("""{"fields":[{"key":"ПрежнееИмя","title":"Имя","type":"string"}]}"""));
            db.DomainObjects.AddRange(person, worker);
            db.DataSetBindingTemplates.Add(template);
            await db.SaveChangesAsync();
        }

        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesEdit);
        var url = $"/api/document-types/{personId}/migrate-field-key";
        using var refused = await editor.PostAsJsonAsync(url, new { oldKey, newKey });
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("Сотрудник", (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());

        using var verification = fixture.Services.CreateScope();
        var stored = verification.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.True(JsonElement.DeepEquals(parentData.RootElement, await ReadDataAsync(person.Id)));
        Assert.True(JsonElement.DeepEquals(childData.RootElement, await ReadDataAsync(worker.Id)));
        using var keptMappings = JsonDocument.Parse(await ReadMappingsAsync());
        Assert.True(keptMappings.RootElement.TryGetProperty(oldKey, out _));
        Assert.False(keptMappings.RootElement.TryGetProperty(newKey, out _));

        // Перенос обычного ключа в той же семье доступен и в данных, и в шаблоне наследника.
        using var renamed = await editor.PutAsJsonAsync($"/api/document-types/{personId}/schema", new
        {
            schema = """{"fields":[{"key":"НовоеИмя","title":"Имя","type":"string"}]}""",
            fieldKeyRenames = new[] { new FieldKeyRename("ПрежнееИмя", "НовоеИмя") },
        });
        renamed.EnsureSuccessStatusCode();
        using var allowed = await editor.PostAsJsonAsync(url, new { oldKey = "ПрежнееИмя", newKey = "НовоеИмя" });
        allowed.EnsureSuccessStatusCode();
        Assert.Equal("Лицо", (await ReadDataAsync(person.Id)).GetProperty("НовоеИмя").GetString());
        Assert.Equal("Работник", (await ReadDataAsync(worker.Id)).GetProperty("НовоеИмя").GetString());
        using var movedMappings = JsonDocument.Parse(await ReadMappingsAsync());
        Assert.Equal("B", movedMappings.RootElement.GetProperty("НовоеИмя").GetString());

        async Task<JsonElement> ReadDataAsync(Guid id) =>
            (await stored.DomainObjects.AsNoTracking().SingleAsync(row => row.Id == id)).Data.RootElement;

        Task<string> ReadMappingsAsync() =>
            stored.DataSetBindingTemplates.Where(row => row.Id == template.Id).Select(row => row.ColumnMappings).SingleAsync();
    }
}
