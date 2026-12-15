using System.Text.Json;
using BHS.CRG.Api.Modules;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.Documents;
using BHS.CRG.Domain.Documents;
using Mediator;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public sealed partial class CoreCatalogProjectionTests
{
    [Theory]
    [InlineData("number", false)]
    [InlineData("string", true)]
    public async Task FirstUnitProjection_PreservesRollbackWhenLegacyWorkTypeCannotBeAdopted(string codeType, bool compatible)
    {
        using var scope = fixture.Services.CreateScope();
        var m = scope.ServiceProvider.GetRequiredService<IMediator>();
        var types = scope.ServiceProvider.GetRequiredService<IRepository<DocumentType>>();
        using var schema = JsonDocument.Parse($$"""
            {"fields":[{"key":"Код","type":"{{codeType}}","tags":["identity:1"]},
              {"key":"Наименование","type":"string","tags":["identity:2"]}]}
            """);
        var legacy = await m.Send(new CreateDocumentTypeCommand("Старый вид работы", CoreRecordTypes.WorkTypeCode,
            DocumentTypeKind.Composite, null, schema, TypeOwner.Core));
        Assert.DoesNotContain(await types.GetAllAsync(), type => type.Code == CoreRecordTypes.UnitCode);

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
            Assert.Contains(warnings, warning => warning.Contains("отката") && warning.Contains(CoreRecordTypes.WorkTypeCode));
        }
    }
}
