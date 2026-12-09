using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Tests.Support;
using BHS.CRG.Application.Common;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Modules.Plan;
using BHS.CRG.Tests.Integration;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Plan;

/// <summary>
/// Тип <c>ПозицияСметы</c> — открытый составной тип модуля <c>plan</c> в таблице модуля (change
/// <c>plan-06-estimate-model</c>, ТЗ TYPE-16): есть при включённом модуле и только тогда.
/// </summary>
[Collection(PlanOnlyCollection.Name)]
public class EstimateRowTypeTests(PlanOnlyHost host)
{
    [Fact]
    public async Task Тип_есть_при_включённом_модуле_составной_открытый_в_таблице_модуля()
    {
        await EstimateSeed.ClassifierAsync(host);

        using var scope = host.Services.CreateScope();
        var type = Assert.Single(await scope.ServiceProvider.GetRequiredService<IRepository<DocumentType>>()
            .FindAsync(t => t.Code == PlanRecordTypes.EstimateRowCode));

        Assert.Equal(DocumentTypeKind.Composite, type.Kind);
        Assert.Equal(PlanModule.ModuleCode, type.Module);
        Assert.Equal(SchemaEditLevel.Open, type.EditLevel);
        Assert.Equal(TypeStorage.ModuleTable, type.Storage);
    }

    [Fact]
    public async Task Настройка_позиции_сметы_разрешает_правку_схемы_и_защищает_метаданные()
    {
        await EstimateSeed.ClassifierAsync(host);
        using var editor = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.TypesRead, CorePermissions.TypesEdit);
        var types = await editor.GetFromJsonAsync<JsonElement[]>("/api/document-types?kind=Composite");
        var type = Assert.Single(types!, value => value.GetProperty("code").GetString() == PlanRecordTypes.EstimateRowCode);
        var url = $"/api/document-types/{type.GetProperty("id").GetGuid()}";
        Assert.True(type.GetProperty("isSystemManaged").GetBoolean());
        var actions = type.GetProperty("definitionActions");
        Assert.True(actions.GetProperty("editSchema").GetBoolean());
        Assert.False(actions.GetProperty("editMetadata").GetBoolean());
        Assert.False(actions.GetProperty("delete").GetBoolean());

        using var refused = await editor.PutAsJsonAsync(url + "/group", new { group = "Произвольная группа" });
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        using var saved = await editor.PutAsJsonAsync(url + "/schema", new
        {
            schema = """{"fields":[{"key":"КомментарийСметчика","title":"Комментарий сметчика","type":"string"}]}""",
        });
        saved.EnsureSuccessStatusCode();
        var result = await saved.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("КомментарийСметчика", result.GetProperty("schema").GetRawText());
    }

    /// <summary>Тэгов <c>estimate.*</c> модуль не объявляет: деньги и расценка — колонки (ТЗ TYPE-16).</summary>
    [Fact]
    public void Тэгов_estimate_модуль_не_объявляет() =>
        Assert.DoesNotContain(((BHS.CRG.Modules.IAppModule)new PlanModule()).Tags, t => t.Code.StartsWith("estimate.", StringComparison.Ordinal));
}

/// <summary>Тот же тип на умолчательном хосте, где модуль <c>plan</c> выключен: его нет (ТЗ TYPE-16, AUTH-19).</summary>
[Collection("Integration")]
public class EstimateRowTypeWithoutModuleTests(IntegrationTestFixture fixture)
{
    [Fact]
    public async Task Без_модуля_типа_нет()
    {
        _ = fixture.CreateClient();
        using var scope = fixture.Services.CreateScope();

        var registry = scope.ServiceProvider.GetRequiredService<BHS.CRG.Modules.ModuleRegistry>();
        Assert.DoesNotContain(registry.Enabled, m => m.Code == PlanModule.ModuleCode);
        Assert.Empty(await scope.ServiceProvider.GetRequiredService<IRepository<DocumentType>>()
            .FindAsync(t => t.Code == PlanRecordTypes.EstimateRowCode));
    }
}
