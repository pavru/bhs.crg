using System.Text.Json;
using System.Text.Json.Nodes;
using BHS.CRG.Api.Modules;
using BHS.CRG.Application.Backup;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Infrastructure.Backup;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Modules;
using BHS.CRG.Modules.Ports;
using BHS.CRG.Modules.Work;
using Mediator;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public sealed partial class RestoreWorkCatalogTypesTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task ForeignCopy_ReplacesCatalogsHeldByFactoryWorkLine(bool copyLine, bool workEnabled)
    {
        BackupManifest manifest;
        Guid oldLine;
        Guid oldUnit;
        await using (var enabled = new WorkCatalogRestoreHost(restoreCatalogDefinitions: true))
        {
            await enabled.ResetDatabaseAsync();
            using (var source = enabled.Services.CreateScope())
            {
                await source.ServiceProvider.ProjectCatalogsAsync();
                var types = await ReadTypesAsync(source);
                manifest = CatalogCopy(types.Values.Where(type => copyLine || type.Code != WorkRecordTypes.LineDetailsCode)
                    .Select(CopyDefinition).ToArray());
            }
            await enabled.ResetDatabaseAsync();
            using var target = enabled.Services.CreateScope();
            await target.ServiceProvider.ProjectCatalogsAsync();
            var local = await ReadTypesAsync(target);
            oldLine = TypeByCode(local, WorkRecordTypes.LineDetailsCode).Id;
            oldUnit = TypeByCode(local, CoreRecordTypes.UnitCode).Id;
            if (workEnabled)
            {
                await VerifyRestoreAsync(target);
                return;
            }
        }

        await using var disabled = new WorkCatalogRestoreHost(restoreCatalogDefinitions: true, workEnabled: false);
        using var disabledScope = disabled.Services.CreateScope();
        Assert.False(disabledScope.ServiceProvider.GetRequiredService<ModuleRegistry>().IsEnabled(WorkModule.ModuleCode));
        // 2T ещё не подключил целевую проекцию к штатному запуску нового хоста.
        await disabledScope.ServiceProvider.ProjectCatalogsAsync();
        Assert.Contains(oldLine, (await ReadTypesAsync(disabledScope)).Keys);
        await VerifyRestoreAsync(disabledScope);

        async Task VerifyRestoreAsync(IServiceScope target)
        {
            var report = await RestoreManifestAsync(target, manifest);
            Assert.True(report.Success, string.Join(" | ", report.Warnings));
            var saved = await ReadTypesAsync(target);
            Assert.DoesNotContain(oldLine, saved.Keys);
            Assert.DoesNotContain(oldUnit, saved.Keys);
            foreach (var restored in manifest.DocumentTypes) Assert.Contains(restored.Id, saved.Keys);
            var unit = TypeByCode(saved, CoreRecordTypes.UnitCode);
            var work = TypeByCode(saved, CoreRecordTypes.WorkTypeCode);
            var variant = TypeByCode(saved, CoreRecordTypes.WorkVariantCode);
            Assert.Equal(unit.Id, DocumentTypeSchemaReader.Field(work.Id, CoreRecordTypes.UnitCode, saved)?.TypeId);
            Assert.Equal(work.Id, DocumentTypeSchemaReader.Field(variant.Id, CoreRecordTypes.WorkVariantWorkTypeKey, saved)?.TypeId);
            if (workEnabled)
            {
                var line = TypeByCode(saved, WorkRecordTypes.LineDetailsCode);
                Assert.Equal(variant.Id, DocumentTypeSchemaReader.Field(line.Id, "Вариант", saved)?.TypeId);
                Assert.Equal(unit.Id, DocumentTypeSchemaReader.Field(line.Id, "Единица", saved)?.TypeId);
            }
            else Assert.DoesNotContain(saved.Values, type => type.Code == WorkRecordTypes.LineDetailsCode);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ForeignCopy_ReplacesUnitsWhenSharedWorkTypeIsUpdated(bool retainedHolder, bool sharedSubtype)
    {
        await using var target = new WorkCatalogRestoreHost(restoreCatalogDefinitions: true);
        await target.ResetDatabaseAsync();
        using var scope = target.Services.CreateScope();
        await scope.ServiceProvider.ProjectCatalogsAsync();
        var local = await ReadTypesAsync(scope);
        var unit = TypeByCode(local, CoreRecordTypes.UnitCode);
        var work = TypeByCode(local, CoreRecordTypes.WorkTypeCode);
        var newUnit = Guid.NewGuid();
        using var schema = JsonDocument.Parse(work.Schema.RootElement.GetRawText()
            .Replace(unit.Id.ToString(), newUnit.ToString(), StringComparison.OrdinalIgnoreCase));
        var items = new List<BackupDocumentType>
        {
            CopyDefinition(unit) with { Id = newUnit },
            CopyDefinition(work) with { Schema = schema.RootElement },
        };
        var m = scope.ServiceProvider.GetRequiredService<IMediator>();
        if (sharedSubtype)
        {
            var subtype = await m.Send(new CreateDocumentTypeCommand("Подтип единиц", "LegacyUnitsSubtype",
                DocumentTypeKind.Composite, unit.Id, JsonDocument.Parse("""{"fields":[]}"""), TypeOwner.Core));
            items.Add(CopyDefinition(subtype) with { ParentId = newUnit });
        }
        if (retainedHolder)
            await CreateTypeAsync(scope, HolderCode, schema: $$"""
                {"groups":[{"name":"Держатели","fields":[{"key":"Ед","type":"complex","typeId":"{{unit.Id:N}}"}]}]}
                """);

        var report = await RestoreManifestAsync(scope, CatalogCopy(items.ToArray()));
        var stored = await ReadTypesAsync(scope);
        Assert.True(report.Success != retainedHolder, string.Join(" | ", report.Warnings));
        Assert.Equal(!retainedHolder, stored.ContainsKey(newUnit));
        Assert.Equal(retainedHolder, stored.ContainsKey(unit.Id));
        var expectedUnit = retainedHolder ? unit.Id : newUnit;
        Assert.Equal(expectedUnit, DocumentTypeSchemaReader.Field(work.Id, CoreRecordTypes.UnitCode, stored)?.TypeId);
        if (sharedSubtype) Assert.Equal(expectedUnit, stored[items[2].Id].ParentId);
        if (retainedHolder)
        {
            Assert.Contains(report.Warnings, warning => warning.Contains("public.document_types.Schema"));
            Assert.Contains(TypeByCode(local, WorkRecordTypes.LineDetailsCode).Id, stored.Keys);
        }
    }

    [Fact]
    public async Task LegacyCopyWithUnits_CannotOpenConflictingPreviousProjectionOnTarget()
    {
        await using var target = new WorkCatalogRestoreHost(restoreCatalogDefinitions: true);
        await target.ResetDatabaseAsync();
        using var scope = target.Services.CreateScope();
        var m = scope.ServiceProvider.GetRequiredService<IMediator>();
        using var schema = JsonDocument.Parse("""
            {"fields":[{"key":"Код","type":"number","tags":["identity:1"]},
                {"key":"Наименование","type":"string","tags":["identity:2"]}]}
            """);
        var work = await m.Send(new CreateDocumentTypeCommand("Старый вид работы", CoreRecordTypes.WorkTypeCode,
            DocumentTypeKind.Composite, null, schema, TypeOwner.Core));
        var unit = CatalogDefinition(CoreRecordTypes.UnitCode, "Справочник единиц из копии");
        var report = await RestoreManifestAsync(scope, CatalogCopy(unit));
        Assert.False(report.Success);
        Assert.Contains(report.Warnings, warning => warning.Contains("откате") && warning.Contains("Код")
            && warning.Contains(CoreRecordTypes.WorkTypeCode));
        var saved = await ReadTypesAsync(scope);
        Assert.DoesNotContain(unit.Id, saved.Keys);
        Assert.True(JsonElement.DeepEquals(schema.RootElement, saved[work.Id].Schema.RootElement));
        Assert.Empty(scope.ServiceProvider.GetRequiredService<IRestoreAftercare>().PreviousCatalogRollbackConflicts(saved.Values.ToArray()));
    }

    [Fact]
    public async Task LegacyWorkCopy_RemovesLocalEmptyUnitsBeforeActivatingAnOldConflict()
    {
        await using var target = new WorkCatalogRestoreHost(restoreCatalogDefinitions: true);
        await target.ResetDatabaseAsync();
        using var scope = target.Services.CreateScope();
        var m = scope.ServiceProvider.GetRequiredService<IMediator>();
        var unit = Assert.IsType<DocumentType>(await m.Send(new ProjectModuleTypeCommand(CoreRecordTypes.Unit)));
        using var schema = JsonDocument.Parse("""
            {"fields":[{"key":"Код","type":"number","tags":["identity:1"]},
                {"key":"Наименование","type":"string","tags":["identity:2"]}]}
            """);
        var work = CatalogDefinition(CoreRecordTypes.WorkTypeCode, "Старый вид работы") with { Schema = schema.RootElement };
        var report = await RestoreManifestAsync(scope, CatalogCopy(work));
        Assert.True(report.Success, string.Join(" | ", report.Warnings));
        Assert.Contains(report.Warnings, warning => warning.Contains("Пустое системное определение")
            && warning.Contains(unit.Name));
        var saved = await ReadTypesAsync(scope);
        Assert.DoesNotContain(saved.Values, type => type.Code == CoreRecordTypes.UnitCode);
        Assert.True(JsonElement.DeepEquals(work.Schema, saved[work.Id].Schema.RootElement));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyWorkCopy_ReportsDeferredLineProjectionAndPreservesLegacyType(bool incompatibleTarget)
    {
        await using var target = new WorkCatalogRestoreHost(restoreCatalogDefinitions: true);
        await target.ResetDatabaseAsync();
        using var scope = target.Services.CreateScope();
        await scope.ServiceProvider.ProjectCatalogsAsync();
        var (code, name, field, module) = incompatibleTarget
            ? (CoreRecordTypes.WorkVariantCode, "Старый вариант работ", "ВидРаботы", "id")
            : (WorkRecordTypes.LineDetailsCode, "Старые сведения строки", "Сведение", WorkModule.ModuleCode);
        using var schema = JsonDocument.Parse($$"""{"fields":[{"key":"{{field}}","type":"string"}]}""");
        var legacy = CatalogDefinition(code, name) with { Module = module, Schema = schema.RootElement };
        var dependencyCodes = new[] { CoreRecordTypes.UnitCode, CoreRecordTypes.WorkTypeCode, CoreRecordTypes.WorkVariantCode };
        var dependencies = (await ReadTypesAsync(scope)).Values.Where(type =>
            type.Code != code && dependencyCodes.Contains(type.Code)).Select(CopyDefinition);
        var report = await RestoreManifestAsync(scope, CatalogCopy([.. dependencies, legacy]));
        Assert.True(report.Success, string.Join(" | ", report.Warnings));
        var reason = incompatibleTarget ? $"нет совместимого корня «{CoreRecordTypes.WorkVariantCode}»" : name;
        Assert.True(report.Warnings.Any(warning => warning.Contains(WorkRecordTypes.LineDetailsCode)
            && warning.Contains(reason)), string.Join(" | ", report.Warnings));
        var saved = await ReadTypesAsync(scope);
        Assert.True(JsonElement.DeepEquals(legacy.Schema, saved[legacy.Id].Schema.RootElement));
        Assert.False(saved.Values.Any(type => type.Code == WorkRecordTypes.LineDetailsCode && type.EditLevel == SchemaEditLevel.Extendable));
        var moduleTypes = scope.ServiceProvider.GetRequiredService<IModuleTypes>();
        Assert.Null(await moduleTypes.FindAsync(WorkRecordTypes.LineDetailsCode));
    }

    [Theory]
    [InlineData("НОМЕНКЛАТУРА", false, false)]
    [InlineData("НОМЕНКЛАТУРА", true, false)]
    [InlineData(CoreRecordTypes.NomenclatureCode, false, true)]
    [InlineData("ImportedNomenclature", false, true)]
    public async Task RestoreNomenclaturePreservesLocalRootWhenCodesDifferOnlyByCase(
        string code, bool replaceUnit, bool expectedSuccess)
    {
        await using var host = new WorkCatalogRestoreHost(restoreCatalogDefinitions: true);
        await host.ResetDatabaseAsync();
        BackupDocumentType incoming;
        using (var source = host.Services.CreateScope())
        {
            using var schema = JsonDocument.Parse("""
                {"tags":["role.nomenclature"],"fields":[{"key":"Наименование","type":"string","tags":["identity"]}]}
                """);
            var definition = await source.ServiceProvider.GetRequiredService<IMediator>().Send(new CreateDocumentTypeCommand(
                "Номенклатура источника", code, DocumentTypeKind.Composite, null, schema, TypeOwner.Core));
            incoming = CopyDefinition(definition) with
            {
                Schema = definition.Schema.RootElement.Clone(),
                PluginBindings = definition.PluginBindings.RootElement.Clone(),
            };
        }

        await host.ResetDatabaseAsync();
        using var target = host.Services.CreateScope();
        await target.ServiceProvider.ProjectCatalogsAsync();
        var before = await ReadTypesAsync(target);
        var local = TypeByCode(before, CoreRecordTypes.NomenclatureCode);
        var unit = TypeByCode(before, CoreRecordTypes.UnitCode);
        var incomingUnit = CopyDefinition(unit) with { Id = Guid.NewGuid() };
        var report = await RestoreManifestAsync(target, replaceUnit ? CatalogCopy(incoming, incomingUnit) : CatalogCopy(incoming));

        Assert.True(report.Success == expectedSuccess, string.Join(" | ", report.Warnings));
        var saved = await ReadTypesAsync(target);
        Assert.Equal(expectedSuccess, saved.ContainsKey(incoming.Id));
        Assert.Equal(!expectedSuccess, saved.ContainsKey(local.Id));
        Assert.Contains(unit.Id, saved.Keys);
        Assert.DoesNotContain(incomingUnit.Id, saved.Keys);
        if (!expectedSuccess)
            Assert.Contains(report.Warnings, warning => warning.Contains("разные справочники номенклатуры"));
    }

    [Theory]
    [InlineData(false, "")]
    [InlineData(true, "")]
    [InlineData(false, "extension")]
    [InlineData(false, "holder")]
    [InlineData(false, "copy")]
    [InlineData(false, "race")]
    public async Task ExactRootRestoreDoesNotReplaceCaseVariantAndUsesSavedFactoryTarget(bool usedUnits, string obstruction)
    {
        await using var target = new WorkCatalogRestoreHost(restoreCatalogDefinitions: true);
        await target.ResetDatabaseAsync();
        using var scope = target.Services.CreateScope();
        var m = scope.ServiceProvider.GetRequiredService<IMediator>();
        var lowerUnits = await CreateTypeAsync(scope, CoreRecordTypes.UnitCode.ToLowerInvariant());
        if (usedUnits)
            await m.Send(new CreateCommonDataEntryCommand("м", lowerUnits.Id, JsonDocument.Parse("{}"),
                CatalogScope.System, null));
        await scope.ServiceProvider.ProjectCatalogsAsync();
        var before = await ReadTypesAsync(scope);
        var work = TypeByCode(before, CoreRecordTypes.WorkTypeCode);
        Assert.Equal(lowerUnits.Id, DocumentTypeSchemaReader.Field(work.Id, CoreRecordTypes.UnitCode, before)?.TypeId);
        var incomingUnit = CatalogDefinition(CoreRecordTypes.UnitCode, "Точный справочник из копии");
        var unitReport = await RestoreManifestAsync(scope, CatalogCopy(incomingUnit));
        Assert.True(unitReport.Success, string.Join(" | ", unitReport.Warnings));
        var after = await ReadTypesAsync(scope);
        Assert.Contains(lowerUnits.Id, after.Keys);
        Assert.Contains(incomingUnit.Id, after.Keys);
        Assert.Equal(lowerUnits.Id, DocumentTypeSchemaReader.Field(work.Id, CoreRecordTypes.UnitCode, after)?.TypeId);

        if (obstruction == "extension")
            await ExtendWorkAsync();
        if (obstruction == "race")
        {
            target.BeforeTypeDelete.TypeId = work.Id;
            target.BeforeTypeDelete.BeforeLock = ExtendWorkAsync;
        }
        var holderSchema = $$"""{"fields":[{"key":"Работа","type":"complex","typeId":"{{work.Id:N}}"}]}""";
        if (obstruction == "holder") await CreateTypeAsync(scope, HolderCode, schema: holderSchema);
        var incomingWork = CopyDefinition(after[work.Id]) with { Id = Guid.NewGuid() };
        using var draftHolder = JsonDocument.Parse(holderSchema);
        var incomingHolder = CatalogDefinition(HolderCode, "Форма из копии") with { Schema = draftHolder.RootElement };
        var report = await RestoreManifestAsync(scope, obstruction == "copy"
            ? CatalogCopy(incomingWork, incomingHolder) : CatalogCopy(incomingWork));
        var saved = await ReadTypesAsync(scope);
        var success = obstruction.Length == 0;
        Assert.True(report.Success == success, string.Join(" | ", report.Warnings));
        Assert.Equal(!success, saved.ContainsKey(work.Id));
        Assert.Equal(success, saved.ContainsKey(incomingWork.Id));
        Assert.Contains(lowerUnits.Id, saved.Keys);
        Assert.Contains(incomingUnit.Id, saved.Keys);
        if (success)
        {
            var variant = TypeByCode(saved, CoreRecordTypes.WorkVariantCode);
            Assert.Equal(incomingWork.Id, DocumentTypeSchemaReader.Field(variant.Id, CoreRecordTypes.WorkVariantWorkTypeKey, saved)?.TypeId);
        }
        else
        {
            Assert.Contains(TypeByCode(after, WorkRecordTypes.LineDetailsCode).Id, saved.Keys);
            Assert.DoesNotContain(incomingHolder.Id, saved.Keys);
            var reason = obstruction switch
            {
                "extension" => "местная схема отличается от заводской",
                "copy" => "схема типа из копии",
                "race" => "изменился во время восстановления",
                _ => "public.document_types.Schema",
            };
            Assert.True(report.Warnings.Any(warning => warning.Contains(reason)), string.Join(" | ", report.Warnings));
            if (obstruction is "extension" or "race")
                Assert.Contains(DocumentTypeSchemaReader.OwnFields(saved[work.Id].Schema), field => field.Key == "Допуск");
        }

        async Task ExtendWorkAsync(CancellationToken ct = default)
        {
            using var edit = target.Services.CreateScope();
            var draft = JsonNode.Parse(after[work.Id].Schema.RootElement.GetRawText())!;
            draft["fields"]!.AsArray().Add(new JsonObject { ["key"] = "Допуск", ["type"] = "string" });
            await edit.ServiceProvider.GetRequiredService<IMediator>()
                .Send(new UpdateDocumentTypeSchemaCommand(work.Id, JsonDocument.Parse(draft.ToJsonString())), ct);
        }
    }

    private static Task<Dictionary<Guid, DocumentType>> ReadTypesAsync(IServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<AppDbContext>().DocumentTypes.AsNoTracking().ToDictionaryAsync(type => type.Id);

    private static DocumentType TypeByCode(Dictionary<Guid, DocumentType> types, string code) =>
        Assert.Single(types.Values, type => type.Code == code);

    private static BackupManifest CatalogCopy(params BackupDocumentType[] types) =>
        new(BackupService.CurrentSchemaVersion, BackupService.CurrentAppVersion, DateTimeOffset.UtcNow,
            types, [], [], [], KnowsDirectoryRoles: true);

    private static BackupDocumentType CatalogDefinition(string code, string name) =>
        new(Guid.NewGuid(), name, code, nameof(DocumentTypeKind.Composite), null, false,
            JsonSerializer.SerializeToElement(new { fields = Array.Empty<object>() }),
            JsonSerializer.SerializeToElement(Array.Empty<object>()), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
            Module: TypeOwner.Core);

    private static BackupDocumentType CopyDefinition(DocumentType type) =>
        new(type.Id, type.Name, type.Code, type.Kind.ToString(), type.ParentId, type.IsAbstract,
            type.Schema.RootElement, type.PluginBindings.RootElement, type.CreatedAt, type.UpdatedAt,
            Group: type.Group, Module: type.Module, Storage: type.Storage.ToString(),
            EditLevel: type.EditLevel.ToString(), Visibility: type.Visibility.ToString());
}
