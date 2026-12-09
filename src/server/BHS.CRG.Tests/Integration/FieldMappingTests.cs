using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using BHS.CRG.Api.Auth;
using BHS.CRG.Modules.Costs;
using BHS.CRG.Tests.Support;

namespace BHS.CRG.Tests.Integration;

/// <summary>
/// Адрес экрана «Сопоставление полей» и строка-сигнал в настройках модуля (issue #1101) — на живом
/// хосте с включённым модулем счетов.
/// </summary>
[Collection("Integration")]
public class FieldMappingTests(InvoiceLineHost host) : InvoiceLineTestBase(host)
{
    /// <summary>
    /// Экран и строка-сигнал отвечают разными адресами под разными правами — и обязаны говорить одно:
    /// сводка в «Настройках», расходящаяся с экраном, отправляла бы человека чинить то, чего нет.
    /// </summary>
    [Fact]
    public async Task Экран_и_сводка_в_настройках_говорят_одно()
    {
        var (client, _) = await SignInAsync(SystemRoles.Admin);

        var screen = (await client.GetFromJsonAsync<JsonElement>("/api/field-mapping"))
            .GetProperty("modules").EnumerateArray().Single(m => m.GetProperty("code").GetString() == "costs");
        var signal = (await client.GetFromJsonAsync<JsonElement>("/api/settings/modules"))
            .GetProperty("modules").EnumerateArray().Single(m => m.GetProperty("code").GetString() == "costs")
            .GetProperty("mapping");

        // Два справочника и два обязательных поля организаций. Необязательные поля номенклатуры (артикул
        // и единица, issue #1512) в счёт незакрытого не идут: без них модуль работает, только беднее.
        Assert.Equal(4, screen.GetProperty("total").GetInt32());
        Assert.Equal(screen.GetProperty("total").GetInt32(), signal.GetProperty("total").GetInt32());
        Assert.Equal(screen.GetProperty("unmet").GetInt32(), signal.GetProperty("unmet").GetInt32());
        Assert.Equal(
            screen.GetProperty("notWorking").EnumerateArray().Select(x => x.GetString()),
            signal.GetProperty("notWorking").EnumerateArray().Select(x => x.GetString()));

        // Хост заводит справочники с ролями — иначе счета на нём не работали бы; экран обязан это видеть.
        var organizations = screen.GetProperty("groups").EnumerateArray()
            .Single(g => g.GetProperty("role").GetString() == "role.organization");
        Assert.Equal("mapped", organizations.GetProperty("state").GetString());
        // Сокращённое название (issue #1473) — необязательным полем: экран его показывает, в счёт не идёт.
        Assert.Equal(
            new[] { "org.inn", "org.name", "org.shortName" },
            organizations.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("tag").GetString()));

        // Артикул и единицу номенклатуры администратор видит на экране — иначе их негде назначить.
        var nomenclature = screen.GetProperty("groups").EnumerateArray()
            .Single(g => g.GetProperty("role").GetString() == "role.nomenclature");
        Assert.Equal(
            new[] { "nomenclature.article", "nomenclature.unit" },
            nomenclature.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("tag").GetString()));
    }

    [Fact]
    public async Task Читатель_видит_сопоставления_без_кандидатов_и_действий()
    {
        var organization = await TypeAsync(TestDirectories.OrganizationCode, "Организация");
        using var editor = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.TypesRead, CorePermissions.TypesEdit);
        var address = $"/api/document-types/{organization}";
        var type = await editor.GetFromJsonAsync<JsonElement>(address);
        var schema = JsonNode.Parse(type.GetProperty("schema").GetRawText())!.AsObject();
        var seedFields = schema["fields"]!.AsArray();
        seedFields.Add(new JsonObject { ["key"] = "ReadOnlyMappingExample", ["title"] = "Доступное поле", ["type"] = "string" });
        using var changed = await editor.PutAsJsonAsync(address + "/schema", new { schema = schema.ToJsonString() });
        changed.EnsureSuccessStatusCode();
        using var reader = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.TypesRead);
        var view = await reader.GetFromJsonAsync<JsonElement>("/api/field-mapping");
        var groups = view.GetProperty("modules").EnumerateArray()
            .SelectMany(module => module.GetProperty("groups").EnumerateArray()).ToArray();
        Assert.NotEmpty(groups);
        Assert.All(groups, group => Assert.Empty(group.GetProperty("candidates").EnumerateArray()));
        var fields = groups.SelectMany(group => group.GetProperty("rows").EnumerateArray())
            .SelectMany(row => row.GetProperty("fields").EnumerateArray()).ToArray();
        Assert.NotEmpty(fields);
        Assert.All(fields, field => Assert.False(field.GetProperty("tagEditable").GetBoolean()));
    }

    [Fact]
    public async Task Статья_вне_строек_сохраняет_доступную_схему_при_защите_метаданных()
    {
        using var editor = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.TypesRead, CorePermissions.TypesEdit);
        var types = await editor.GetFromJsonAsync<JsonElement[]>("/api/document-types?kind=Document");
        var type = Assert.Single(types!, value => value.GetProperty("code").GetString() == CostsRecordTypes.ArticleCode);
        var address = $"/api/document-types/{type.GetProperty("id").GetGuid()}";
        var actions = type.GetProperty("definitionActions");
        Assert.True(type.GetProperty("isSystemManaged").GetBoolean());
        Assert.False(actions.GetProperty("editMetadata").GetBoolean());
        Assert.True(actions.GetProperty("editSchema").GetBoolean());

        using var refusal = await editor.PutAsJsonAsync(address + "/abstract", new { isAbstract = true });
        Assert.Equal(HttpStatusCode.Conflict, refusal.StatusCode);
        var schema = JsonNode.Parse(type.GetProperty("schema").GetRawText())!.AsObject();
        schema["fields"]!.AsArray().Add(new JsonObject { ["key"] = "Notes", ["title"] = "Комментарий", ["type"] = "string" });
        using var saved = await editor.PutAsJsonAsync(address + "/schema", new { schema = schema.ToJsonString() });
        saved.EnsureSuccessStatusCode();
        var result = await saved.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("Notes", result.GetProperty("schema").GetRawText());
    }

    /// <summary>Без права чтения определений сопоставления закрыты.</summary>
    [Fact]
    public async Task Без_права_на_типы_экран_закрыт()
    {
        using var user = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.CatalogRead);

        Assert.Equal(HttpStatusCode.Forbidden, (await user.GetAsync("/api/field-mapping")).StatusCode);
    }
}
