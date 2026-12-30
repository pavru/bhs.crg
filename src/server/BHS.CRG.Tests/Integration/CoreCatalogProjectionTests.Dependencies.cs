using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Api.Modules;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public sealed partial class CoreCatalogProjectionTests
{
    [Fact]
    public async Task LegacyVariantWithConstructionWorkTypeKeepsItsSavedReference()
    {
        var (units, workType) = await seed.ClassifierAsync();
        var unit = await seed.RecordAsync(units.Id, "м");
        var site = await seed.SendAsync(new CreateConstructionCommand("Стройка", Guid.NewGuid()));
        var variantType = await seed.TypeAsync(CoreRecordTypes.WorkVariantCode, "Старые варианты работ", $$"""
            {"fields":[{"key":"Наименование","type":"string"},
                       {"key":"ВидРаботы","type":"complex","typeId":"{{workType.Id}}"}]}
            """);
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.WorkTypesEdit,
            CorePermissions.CatalogRead);
        using var workResponse = await editor.PostAsJsonAsync("/api/work-types", new
        {
            displayName = "Монтаж", scope = "Construction", scopeId = site.Id, compositeTypeId = workType.Id,
            data = WorkTypeSeed.WorkTypeData("01", "Монтаж", unit),
        });
        Assert.Equal(HttpStatusCode.OK, workResponse.StatusCode);
        var workId = (await workResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var work = (await seed.SendAsync(new GetCommonDataEntryQuery(workId)))!;
        using var variantResponse = await editor.PostAsJsonAsync("/api/work-variants", new
        {
            displayName = "В лотке", scope = "Construction", scopeId = site.Id, compositeTypeId = variantType.Id,
            data = WorkVariantSeed.Data(work, "В лотке"),
        });
        Assert.Equal(HttpStatusCode.OK, variantResponse.StatusCode);
        var variantId = (await variantResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var row = await RowSnapshotAsync(variantId);

        using var scope = fixture.Services.CreateScope();
        var warnings = new List<string>();
        await scope.ServiceProvider.ProjectModuleTypesAsync(warnings: warnings);
        Assert.Empty(warnings);
        Assert.Equal(SchemaEditLevel.Extendable, (await TypeSnapshotAsync(variantType.Id)).Level);
        Assert.Equal(row, await RowSnapshotAsync(variantId));
    }

    [Fact]
    public async Task EmptyDatabaseProjectsCatalogsInDependencyOrderAndKeepsTheirVersionsOnRepeat()
    {
        using var scope = fixture.Services.CreateScope();
        var codes = CoreRecordTypes.All.SkipWhile(spec => spec != CoreRecordTypes.Unit).Select(spec => spec.Code).ToArray();
        Assert.Empty(await CatalogsAsync());
        var warnings = new List<string>();
        await scope.ServiceProvider.ProjectModuleTypesAsync(warnings: warnings);
        Assert.Empty(warnings);
        var catalogs = await CatalogsAsync();
        Assert.Equal(codes.Order(), catalogs.Select(type => type.Code).Order());
        var byId = catalogs.ToDictionary(type => type.Id);
        var units = Assert.Single(catalogs, type => type.Code == CoreRecordTypes.UnitCode);
        var nomenclature = Assert.Single(catalogs, type => type.Code == CoreRecordTypes.NomenclatureCode);
        var work = Assert.Single(catalogs, type => type.Code == CoreRecordTypes.WorkTypeCode);
        var variant = Assert.Single(catalogs, type => type.Code == CoreRecordTypes.WorkVariantCode);
        Assert.Equal(units.Id, DocumentTypeSchemaReader.Field(nomenclature.Id, CoreRecordTypes.UnitCode, byId)?.TypeId);
        Assert.Equal(units.Id, DocumentTypeSchemaReader.Field(work.Id, CoreRecordTypes.UnitCode, byId)?.TypeId);
        Assert.Equal(work.Id, DocumentTypeSchemaReader.Field(variant.Id, CoreRecordTypes.WorkVariantWorkTypeKey, byId)?.TypeId);

        await scope.ServiceProvider.ProjectModuleTypesAsync(warnings: warnings);
        Assert.Empty(warnings);
        Assert.Equal(catalogs.Select(Version), (await CatalogsAsync()).Select(Version));

        async Task<DocumentType[]> CatalogsAsync() => await scope.ServiceProvider.GetRequiredService<AppDbContext>()
            .DocumentTypes.AsNoTracking().Where(type => codes.Contains(type.Code)).OrderBy(type => type.Id).ToArrayAsync();

        static (Guid Id, DateTimeOffset UpdatedAt, string Schema) Version(DocumentType type) =>
            (type.Id, type.UpdatedAt, type.Schema.RootElement.GetRawText());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LegacyWorkVariant_DoesNotStopProjectionWhenDependenciesAreCreated(
        bool hasUnmappedRows, bool unitsAlreadyExist)
    {
        using var scope = fixture.Services.CreateScope();
        if (unitsAlreadyExist) await seed.SendAsync(new ProjectModuleTypeCommand(CoreRecordTypes.Unit));
        var variant = await seed.TypeAsync(CoreRecordTypes.WorkVariantCode, "Старые варианты работ",
            """{"fields":[{"key":"Наименование","title":"Прежнее название","type":"string"}]}""");
        var initial = await TypeSnapshotAsync(variant.Id);
        var row = hasUnmappedRows ? await seed.RecordAsync(variant.Id, "В лотке", """{"Наименование":"В лотке"}""") : null;
        (Guid Id, Guid TypeId, string Data, bool Archived)? initialRow = row is null ? null : await RowSnapshotAsync(row.Id);

        var warnings = new List<string>();
        await scope.ServiceProvider.ProjectModuleTypesAsync(warnings: warnings);
        var saved = await TypeSnapshotAsync(variant.Id);
        Assert.Equal(hasUnmappedRows ? SchemaEditLevel.Open : SchemaEditLevel.Extendable, saved.Level);
        if (row is not null)
        {
            Assert.Equal(initial, saved);
            Assert.Equal(initialRow, await RowSnapshotAsync(row.Id));
        }

        var types = await scope.ServiceProvider.GetRequiredService<AppDbContext>().DocumentTypes.AsNoTracking()
            .ToDictionaryAsync(type => type.Id);
        var name = DocumentTypeSchemaReader.Field(variant.Id, CoreRecordTypes.NameField, types);
        Assert.Equal("Прежнее название", name?.Title);
        if (hasUnmappedRows && !unitsAlreadyExist)
        {
            Assert.DoesNotContain(types.Values, type => type.Code is CoreRecordTypes.UnitCode or CoreRecordTypes.WorkTypeCode);
            Assert.Contains(warnings, warning => warning.Contains("отката") && warning.Contains(CoreRecordTypes.WorkVariantCode));
            return;
        }
        var work = Assert.Single(types.Values, type => type.Code == CoreRecordTypes.WorkTypeCode);
        var target = DocumentTypeSchemaReader.Field(variant.Id, CoreRecordTypes.WorkVariantWorkTypeKey, types)?.TypeId;
        if (hasUnmappedRows)
        {
            Assert.Null(target);
            Assert.Contains(warnings, warning => warning.Contains(CoreRecordTypes.WorkVariantCode)
                && warning.Contains("без допустимой ссылки на вид работы"));
        }
        else
        {
            Assert.Equal(work.Id, target);
            Assert.Empty(warnings);
        }
    }
}
