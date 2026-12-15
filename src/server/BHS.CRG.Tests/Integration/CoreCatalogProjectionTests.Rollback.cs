using System.Text.Json;
using BHS.CRG.Api.Modules;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.Documents;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Objects;
using Mediator;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public sealed partial class CoreCatalogProjectionTests
{
    [Fact]
    public async Task ExistingUnits_DoNotAllowProjectionThatWouldDropLegacyKeysOnRollback()
    {
        using var scope = fixture.Services.CreateScope();
        var m = scope.ServiceProvider.GetRequiredService<IMediator>();
        var units = await m.Send(new CreateDocumentTypeCommand("Прежние единицы", CoreRecordTypes.UnitCode,
            DocumentTypeKind.Composite, null, JsonDocument.Parse("""{"fields":[]}"""), "id"));
        var legacy = await m.Send(new CreateDocumentTypeCommand("Старый вид работы", CoreRecordTypes.WorkTypeCode,
            DocumentTypeKind.Composite, null, JsonDocument.Parse("""
                {"fields":[{"key":"Шифр","type":"string","tags":["identity:1"]},
                           {"key":"Описание","type":"string","tags":["identity:2"]}]}
                """), "id"));
        await m.Send(new CreateDocumentTypeCommand("Старые варианты", CoreRecordTypes.WorkVariantCode,
            DocumentTypeKind.Document, null, JsonDocument.Parse("""{"fields":[]}"""), "id"));

        var warnings = new List<string>();
        await scope.ServiceProvider.ProjectModuleTypesAsync(restoreWarnings: warnings);
        using var read = fixture.Services.CreateScope();
        var saved = await read.ServiceProvider.GetRequiredService<IRepository<DocumentType>>().GetAllAsync();
        Assert.Equal("id", Assert.Single(saved, type => type.Id == units.Id).Module);
        var savedWork = Assert.Single(saved, type => type.Id == legacy.Id);
        Assert.Equal("id", savedWork.Module);
        Assert.True(JsonElement.DeepEquals(legacy.Schema.RootElement, savedWork.Schema.RootElement));
        Assert.Contains(warnings, warning => warning.Contains("отката") && warning.Contains("Шифр"));
    }

    [Theory]
    [InlineData("Код", "Наименование", "number", false, false)]
    [InlineData("Код", "Наименование", "string", true, false)]
    [InlineData("Шифр", "Описание", "string", false, false)]
    [InlineData("Шифр", "Описание", "string", false, true)]
    public async Task FirstUnitProjection_PreservesRollbackWhenLegacyWorkTypeCannotBeAdopted(
        string codeKey, string nameKey, string codeType, bool compatible, bool hasLegacyRow)
    {
        using var scope = fixture.Services.CreateScope();
        var m = scope.ServiceProvider.GetRequiredService<IMediator>();
        var types = scope.ServiceProvider.GetRequiredService<IRepository<DocumentType>>();
        using var schema = JsonDocument.Parse($$"""
            {"fields":[{"key":"{{codeKey}}","type":"{{codeType}}","tags":["identity:1"]},
              {"key":"{{nameKey}}","type":"string","tags":["identity:2"]}]}
            """);
        var legacy = await m.Send(new CreateDocumentTypeCommand("Старый вид работы", CoreRecordTypes.WorkTypeCode,
            DocumentTypeKind.Composite, null, schema, TypeOwner.Core));
        Assert.DoesNotContain(await types.GetAllAsync(), type => type.Code == CoreRecordTypes.UnitCode);
        if (hasLegacyRow)
        {
            var records = scope.ServiceProvider.GetRequiredService<IRepository<DomainObject>>();
            await records.AddAsync(DomainObject.Create(legacy.Id, "Старая работа",
                JsonDocument.Parse($$"""{"{{codeKey}}":"W-17","{{nameKey}}":"Открытая прокладка"}"""),
                CatalogScope.System, null));
            await records.SaveChangesAsync();
        }

        var warnings = new List<string>();
        await scope.ServiceProvider.ProjectModuleTypesAsync(restoreWarnings: warnings);
        await scope.ServiceProvider.ProjectModuleTypesAsync(restoreWarnings: warnings);

        using var read = fixture.Services.CreateScope();
        var savedTypes = await read.ServiceProvider.GetRequiredService<IRepository<DocumentType>>().GetAllAsync();
        var saved = Assert.Single(savedTypes, type => type.Code == CoreRecordTypes.WorkTypeCode);
        Assert.Equal(legacy.Id, saved.Id);
        Assert.Equal(compatible ? SchemaEditLevel.Extendable : SchemaEditLevel.Open, saved.EditLevel);
        Assert.Equal(compatible, savedTypes.Any(type => type.Code == CoreRecordTypes.UnitCode));
        Assert.Equal(compatible, savedTypes.Any(type => type.Code == CoreRecordTypes.NomenclatureCode));
        if (compatible)
        {
            Assert.DoesNotContain(warnings, warning => warning.Contains("отката"));
        }
        else
        {
            Assert.True(JsonElement.DeepEquals(schema.RootElement, saved.Schema.RootElement));
            Assert.Contains(warnings, warning => warning.Contains("отката") && warning.Contains(CoreRecordTypes.WorkTypeCode)
                && warning.Contains(codeKey));
        }
    }
}
