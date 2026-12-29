using System.Text.Json;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Objects;
using BHS.CRG.Domain.Schema;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

[Collection("Integration")]
public sealed partial class CoreCatalogProjectionTests(IntegrationTestFixture fixture) : IAsyncLifetime
{
    private readonly WorkTypeSeed seed = new(fixture);

    public Task InitializeAsync() => fixture.ResetDatabaseAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task LegacyTagsAndWorkIdentities_AreAdoptedWithoutDuplicateKeys()
    {
        var unit = await seed.TypeAsync(CoreRecordTypes.UnitCode, "Единицы", """
            {"fields":[{"key":"Наименование","title":17,"type":"string","tags":["identity",null,15]},
                       {"key":"Пометка","type":"string","origin":42}]}
            """);
        var work = await seed.TypeAsync(CoreRecordTypes.WorkTypeCode, "Виды работ", $$"""
            {"fields":[{"key":"КодЗаказчика","type":"string","tags":["identity:1"]},
              {"key":"ИмяЗаказчика","type":"string","tags":["identity:2"]},
              {"key":"ЕдЗаказчика","type":"complex","typeId":"{{unit.Id}}"}]}
            """);

        Assert.Equal(new CoreCatalogProjectionResult(false), await ProjectAsync(CoreRecordTypes.Unit));
        Assert.Equal("Пометка", Assert.Single(Assert.Single((await InventoryAsync(CoreRecordTypes.Unit)).Types).ExtensionFields));
        Assert.Equal(new CoreCatalogProjectionResult(false), await ProjectAsync(CoreRecordTypes.TargetWorkType));
        using var scope = fixture.Services.CreateScope();
        var all = await scope.ServiceProvider.GetRequiredService<IRepository<DocumentType>>().GetAllAsync();
        var projected = Assert.Single(all, type => type.Id == work.Id);
        var keys = WorkTypeKeys.Of(projected, all, [unit.Id]);
        Assert.Equal(("КодЗаказчика", "ИмяЗаказчика", "ЕдЗаказчика"), (keys.Code, keys.Name, keys.Unit));
        var projectedUnit = Assert.Single(DocumentTypeSchemaReader.OwnFields(projected.Schema),
            field => field.Key == "ЕдЗаказчика");
        Assert.True(projectedUnit.ReferenceOnly);
        Assert.Equal(unit.Id, projectedUnit.TypeId);
    }

    [Fact]
    public async Task RoleUnderAnotherCode_IsAdoptedInPlaceWithAnArchivedSubtypeAndSupplierKeys()
    {
        var units = await seed.TypeAsync(CoreRecordTypes.UnitCode, "Единицы");
        var supplierUnits = await seed.TypeAsync("SupplierUnits", "Единицы поставщика", parentId: units.Id);
        var unit = await seed.RecordAsync(supplierUnits.Id, "шт");
        var conventional = await seed.TypeAsync(CoreRecordTypes.NomenclatureCode, "Одноимённый справочник");
        var root = await seed.TypeAsync("SupplierMaterials", "Справочник заказчика", $$"""
            {"tags":["role.nomenclature"],"fields":[
              {"key":"Наименование","type":"string","tags":["identity"]},
              {"key":"КодПоставщика","title":"Артикул поставщика","type":"string","required":true},
              {"key":"ЕдПоставщика","type":"complex","typeId":"{{supplierUnits.Id}}","required":true}]}
            """);
        var subtype = await seed.TypeAsync("SupplierFasteners", "Крепёж",
            """{"fields":[{"key":"Партия","type":"string"}]}""", root.Id);
        var row = await seed.RecordAsync(subtype.Id, "Анкер", JsonSerializer.Serialize(new
        {
            Наименование = "Анкер", КодПоставщика = "A-17", ЕдПоставщика = WorkTypeSeed.Ref(unit), Партия = "X",
        }));
        await seed.ArchiveAsync(row.Id);
        var oldRow = await RowSnapshotAsync(row.Id);
        var oldSubtype = await TypeSnapshotAsync(subtype.Id);
        var oldConventional = await TypeSnapshotAsync(conventional.Id);
        var summary = await InventoryAsync(CoreRecordTypes.Nomenclature);
        Assert.Equal(root.Id, summary.RootId);
        Assert.Null(summary.Reason);

        Assert.Equal(new CoreCatalogProjectionResult(false), await ProjectAsync(CoreRecordTypes.Nomenclature));
        var after = await TypeSnapshotAsync(root.Id);
        Assert.Equal(SchemaEditLevel.Extendable, after.Level);
        using var scope = fixture.Services.CreateScope();
        var all = await scope.ServiceProvider.GetRequiredService<IRepository<DocumentType>>().GetAllAsync();
        var projected = Assert.Single(all, type => type.Id == root.Id);
        var fields = DocumentTypeSchemaReader.OwnFields(projected.Schema);
        Assert.DoesNotContain(fields, field => field.Key is "Артикул" or CoreRecordTypes.UnitCode);
        Assert.Equal(supplierUnits.Id, Assert.Single(fields, field => field.Key == "ЕдПоставщика").TypeId);
        Assert.Equal("КодПоставщика", CoreDirectories.TaggedKey(projected, all, FunctionalTag.NomenclatureArticle));
        Assert.Equal("ЕдПоставщика", CoreDirectories.TaggedKey(projected, all, FunctionalTag.NomenclatureUnit));
        Assert.Equal(oldRow, await RowSnapshotAsync(row.Id));
        Assert.Equal(oldSubtype, await TypeSnapshotAsync(subtype.Id));
        Assert.Equal(oldConventional, await TypeSnapshotAsync(conventional.Id));
        Assert.Equal(new CoreCatalogProjectionResult(false), await ProjectAsync(CoreRecordTypes.Nomenclature));
        Assert.Equal(after, await TypeSnapshotAsync(root.Id));
    }

    [Fact]
    public async Task AmbiguousUnitRootsAreUntouchedAndAnExactRootIsAdoptedWhenItAppears()
    {
        var spec = CoreRecordTypes.Unit;
        var first = await seed.TypeAsync(spec.Code.ToLowerInvariant(), "Прежние единицы");
        var second = await seed.TypeAsync(spec.Code.ToUpperInvariant(), "Другие единицы");
        var card = await seed.RecordAsync(first.Id, "м", """{"Наименование":"м"}""");
        var beforeFirst = await TypeSnapshotAsync(first.Id);
        var beforeSecond = await TypeSnapshotAsync(second.Id);
        var beforeCard = await RowSnapshotAsync(card.Id);
        var ambiguous = await InventoryAsync(spec);
        Assert.Null(ambiguous.RootId);
        Assert.Contains("однозначного корня", ambiguous.Reason);
        Assert.Equal(new CoreCatalogProjectionResult(false, ambiguous.Reason), await ProjectAsync(spec));
        Assert.Equal(beforeFirst, await TypeSnapshotAsync(first.Id));
        Assert.Equal(beforeSecond, await TypeSnapshotAsync(second.Id));

        var exact = await seed.TypeAsync(spec.Code, "Точный справочник единиц");
        Assert.Equal(exact.Id, (await InventoryAsync(spec)).RootId);
        Assert.Equal(new CoreCatalogProjectionResult(false), await ProjectAsync(spec));
        Assert.Equal(SchemaEditLevel.Extendable, (await TypeSnapshotAsync(exact.Id)).Level);
        Assert.Equal(beforeFirst, await TypeSnapshotAsync(first.Id));
        Assert.Equal(beforeSecond, await TypeSnapshotAsync(second.Id));
        Assert.Equal(beforeCard, await RowSnapshotAsync(card.Id));
    }

    [Theory]
    [InlineData("ЕдиницаИзмерения", "Единица измерения", true)]
    [InlineData("ЕдПоставщика", "Ед. поставщика", false)]
    public async Task TextUnitsKeepTheSchemaAndSavedCards(string key, string title, bool tagged)
    {
        await seed.TypeAsync(CoreRecordTypes.UnitCode, "Единицы");
        var tag = tagged ? ""","tags":["nomenclature.unit"]""" : "";
        var root = await seed.TypeAsync("LegacyTextUnits", "Старый справочник", $$"""
            {"tags":["role.nomenclature"],"fields":[
              {"key":"Наименование","type":"string","tags":["identity"]},
              {"key":"{{key}}","title":"{{title}}","type":"string","required":true{{tag}}}]}
            """);
        var row = await seed.RecordAsync(root.Id, "Анкер", $$"""{"Наименование":"Анкер","{{key}}":"шт."}""");
        await seed.ArchiveAsync(row.Id);
        var before = await TypeSnapshotAsync(root.Id);
        var beforeRow = await RowSnapshotAsync(row.Id);

        var summary = await InventoryAsync(CoreRecordTypes.Nomenclature);
        Assert.Equal(root.Id, summary.RootId);
        Assert.Contains("хранит текстовые единицы", summary.Reason);
        Assert.Equal(new CoreCatalogProjectionResult(false, summary.Reason), await ProjectAsync(CoreRecordTypes.Nomenclature));
        Assert.Equal(before, await TypeSnapshotAsync(root.Id));
        Assert.Equal(beforeRow, await RowSnapshotAsync(row.Id));
    }

    [Fact]
    public async Task MissingRootOnlyReportsThatCreationIsNeeded()
    {
        var missing = await InventoryAsync(CoreRecordTypes.Unit);
        Assert.Null(missing.RootId);
        Assert.Null(missing.Reason);
        Assert.Equal(new CoreCatalogProjectionResult(true), await ProjectAsync(CoreRecordTypes.Unit));
        Assert.Null((await InventoryAsync(CoreRecordTypes.Unit)).RootId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUnavailableSavedUnitTargetDefersProjectionWithoutRetargeting(bool exists)
    {
        await seed.TypeAsync(CoreRecordTypes.UnitCode, "Системные единицы");
        var saved = exists ? (await seed.TypeAsync("Packaging", "Тара")).Id : Guid.NewGuid();
        var work = await seed.TypeAsync(CoreRecordTypes.WorkTypeCode, "Прежний вид работы", $$"""
            {"fields":[{"key":"ЕдиницаИзмерения","type":"complex","typeId":"{{saved}}"}]}
            """);
        var before = await TypeSnapshotAsync(work.Id);
        var inventory = await InventoryAsync(CoreRecordTypes.TargetWorkType);
        Assert.Equal(work.Id, inventory.RootId);
        Assert.Contains("несовместимый вид или цель ссылки", inventory.Reason);
        Assert.Equal(new CoreCatalogProjectionResult(false, inventory.Reason), await ProjectAsync(CoreRecordTypes.TargetWorkType));
        Assert.Equal(before, await TypeSnapshotAsync(work.Id));
    }

    private Task<CoreCatalogProjectionResult> ProjectAsync(ModuleTypeSpec spec) =>
        seed.SendAsync(new ProjectCoreCatalogCommand(spec));

    private async Task<CoreCatalogInventory> InventoryAsync(ModuleTypeSpec spec) =>
        Assert.Single(await seed.SendAsync(new CoreCatalogInventoryQuery()), item => item.Catalog == spec.Code);

    private async Task<(Guid Id, string Code, SchemaEditLevel Level, string Schema, DateTimeOffset Version)> TypeSnapshotAsync(Guid id)
    {
        using var scope = fixture.Services.CreateScope();
        var type = (await scope.ServiceProvider.GetRequiredService<IRepository<DocumentType>>().GetByIdAsync(id))!;
        return (type.Id, type.Code, type.EditLevel, type.Schema.RootElement.GetRawText(), type.UpdatedAt);
    }

    private async Task<(Guid Id, Guid TypeId, string Data, bool Archived)> RowSnapshotAsync(Guid id)
    {
        using var scope = fixture.Services.CreateScope();
        var row = (await scope.ServiceProvider.GetRequiredService<IRepository<DomainObject>>().GetByIdAsync(id))!;
        return (row.Id, row.CompositeTypeId, row.Data.RootElement.GetRawText(), row.IsArchived);
    }
}
