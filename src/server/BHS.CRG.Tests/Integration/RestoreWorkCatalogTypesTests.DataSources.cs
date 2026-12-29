using System.Text;
using System.Text.Json;
using BHS.CRG.Application.Backup;
using BHS.CRG.Application.DataSets;
using BHS.CRG.Application.Documents;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Common;
using BHS.CRG.Domain.DataSets;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Schema;
using BHS.CRG.Infrastructure.DataSets;
using BHS.CRG.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public sealed partial class RestoreWorkCatalogTypesTests
{
    private const string VariantSchema = """
        {"tags":["type.union"],"fields":[{"key":"First","type":"string"},{"key":"Other","type":"string"}]}
        """;
    private const string Payload = "Payload";
    private const string First = "First";
    private const string Other = "Other";

    [Theory]
    [InlineData(true, "rule")]
    [InlineData(false, "rule")]
    [InlineData(true, "ref")]
    [InlineData(false, "ref")]
    [InlineData(true, "inline")]
    [InlineData(false, "inline")]
    public async Task RestoreAndCsvConfigurationKeepOnlyTheWinningWrite(bool writeFirst, string targetKind)
    {
        await host.ResetDatabaseAsync();
        using var setup = host.Services.CreateScope();
        var old = await CreateTypeAsync(setup, "SourceOption", DocumentTypeKind.Document);
        var working = await CreateTypeAsync(setup, "WorkingOption", DocumentTypeKind.Document);
        var union = await CreateTypeAsync(setup, "SourceUnion", schema: VariantSchema);
        var selector = targetKind == "rule" ? old : await CreateTypeAsync(setup, "StableSelector", DocumentTypeKind.Document);
        var source = await CreateCsvAsync(DataSets(setup), working.Code, selector.Code);

        async Task<DataSetSourceDto> Configure(Guid? target, string? version, CancellationToken ct)
        {
            using var editor = host.Services.CreateScope();
            var (mapping, rules) = CsvSettings(working.Id, target, targetKind);
            if (targetKind != "rule") rules.Rules[First] = [selector.Id];
            var saved = await DataSets(editor).SetMaterializationAsync(source.Id, union.Id, mapping, rules, null, ct, version);
            Assert.NotNull(saved);
            if (target is { } id)
            {
                if (targetKind == "rule")
                    Assert.Equal(id, Assert.Single(saved.MaterializeDiscriminator!.Rules[First]));
                else
                {
                    var map = saved.MaterializeMapping![First];
                    for (var level = 0; level < 2; level++)
                        map = DataSetMappingValue.ParseInline(map)!.Fields["Nested"];
                    var storedTarget = targetKind == "ref"
                        ? DataSetMappingValue.ParseRef(map)!.TypeId
                        : DataSetMappingValue.ParseInline(map)!.TypeId;
                    Assert.Equal(id, storedTarget);
                }
            }
            return saved;
        }

        async Task AssertPreview(bool hasTarget, CancellationToken ct)
        {
            using var read = host.Services.CreateScope();
            var preview = await DataSets(read).MaterializePreviewAsync(source.Id, 10, null, null, null, null, TestAccess.All, ct);
            Assert.NotNull(preview);
            Assert.Null(preview.Error);
            Assert.Equal(hasTarget || targetKind != "rule" ? [Other, First] : new[] { Other }, preview.Variants);
            Assert.Equal("строка", preview.Rows[0][Other]);
            if (preview.Rows.Count == 1) return;
            var first = JsonSerializer.SerializeToElement(preview.Rows[1][First]);
            if (hasTarget && targetKind != "rule")
                for (var level = 0; level < (targetKind == "ref" ? 2 : 3); level++)
                    first = first.GetProperty("Nested");
            Assert.Equal(hasTarget && targetKind == "ref" ? "🔗 строка" : "строка", first.GetString());
        }

        var initial = await Configure(null, source.MaterializationVersion, default);
        await AssertPreview(hasTarget: false, default);
        ArrangeWrite(old.Id, writeFirst, async ct =>
        {
            if (writeFirst)
            {
                await Configure(old.Id, initial.MaterializationVersion, ct);
                await AssertPreview(hasTarget: true, ct);
            }
            else
                await Assert.ThrowsAsync<ConflictException>(() => Configure(old.Id, initial.MaterializationVersion, ct));
        });

        using var importing = host.Services.CreateScope();
        var (report, copyId) = await RestoreNamesakeAsync(importing, old);
        Assert.Equal(!writeFirst, report.Success);
        var db = importing.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(writeFirst ? old.Id : copyId,
            await db.DocumentTypes.Where(t => t.Code == old.Code).Select(t => t.Id).SingleAsync());

        await AssertPreview(hasTarget: writeFirst, default);
        if (!writeFirst)
        {
            await Assert.ThrowsAsync<ConflictException>(() => Configure(old.Id, initial.MaterializationVersion, default));
            await AssertPreview(hasTarget: false, default);
            await Configure(copyId, initial.MaterializationVersion, default);
            await AssertPreview(hasTarget: true, default);
        }
    }

    [Theory]
    [InlineData("rule")]
    [InlineData("ref")]
    [InlineData("inline")]
    public async Task RestoreChecksIncomingSourceBeforeCommitAndAllowsOldUnrelatedMissingType(string targetKind)
    {
        await host.ResetDatabaseAsync();
        using var setup = host.Services.CreateScope();
        var old = await CreateTypeAsync(setup, "SourceOption", DocumentTypeKind.Document);
        var working = await CreateTypeAsync(setup, "WorkingOption", DocumentTypeKind.Document);
        var union = await CreateTypeAsync(setup, "SourceUnion", schema: VariantSchema);
        var source = await CreateCsvAsync(DataSets(setup), working.Code);
        var copyTypeId = Guid.NewGuid();
        var incomingId = Guid.NewGuid();
        var unrelatedMissing = Guid.NewGuid();
        var db = setup.ServiceProvider.GetRequiredService<AppDbContext>();
        var existing = await db.DataSetSources.SingleAsync(item => item.Id == source.Id);
        var (previousMapping, previousRules) = CsvSettings(working.Id, unrelatedMissing, targetKind);
        existing.SetMaterialization(union.Id, JsonSerializer.Serialize(previousMapping), JsonSerializer.Serialize(previousRules));
        await db.SaveChangesAsync();
        await db.Entry(existing).ReloadAsync();

        async Task<RestoreReport> Import(Guid target)
        {
            using var importing = host.Services.CreateScope();
            var (mapping, rules) = CsvSettings(working.Id, target, targetKind);
            var incoming = new BackupDataSetSource(incomingId, source.FileId, "Из копии", source.SheetOrPath, null,
                "[]", 0, null, null, null, null, null, null, union.Id, JsonSerializer.Serialize(mapping),
                JsonSerializer.Serialize(rules), null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
            return await RestoreTypeAsync(importing, old, copyTypeId, old.Schema.RootElement, [incoming]);
        }

        var rejected = await Import(old.Id);
        Assert.False(rejected.Success);
        Assert.Contains(rejected.Warnings, item => item.Contains("«Из копии»") && item.Contains("из копии ссылается")
            && item.Contains(incomingId.ToString()) && item.Contains(old.Id.ToString())
            && item.Contains("public.dataset_sources.Materialize"));
        Assert.DoesNotContain(rejected.Warnings, item => item.Contains("на пустую систему") || item.Contains("заменён одноимённым"));
        Assert.False(await db.DataSetSources.AnyAsync(s => s.Id == incomingId));
        Assert.True(await db.DocumentTypes.AnyAsync(t => t.Id == old.Id));

        Assert.True((await Import(unrelatedMissing)).Success);
        Assert.True(await db.DataSetSources.AnyAsync(s => s.Id == incomingId));
        Assert.False(await db.DocumentTypes.AnyAsync(t => t.Id == old.Id));
        var kept = await db.DataSetSources.AsNoTracking().SingleAsync(item => item.Id == source.Id);
        Assert.Equal((existing.MaterializeMapping, existing.MaterializeDiscriminator),
            (kept.MaterializeMapping, kept.MaterializeDiscriminator));
    }

    [Theory]
    [InlineData("rule")]
    [InlineData("ref")]
    [InlineData("inline")]
    public async Task CopyAndEditPreserveOnlyPreviouslyBrokenTargetsInPlace(string targetKind)
    {
        await host.ResetDatabaseAsync();
        using var setup = host.Services.CreateScope();
        var operating = await CreateTypeAsync(setup, "WorkingOption", DocumentTypeKind.Document);
        var another = await CreateTypeAsync(setup, "SpareOption", DocumentTypeKind.Document);
        var union = await CreateTypeAsync(setup, "SourceUnion", schema: VariantSchema);
        var svc = DataSets(setup);
        var source = await CreateCsvAsync(svc, operating.Code);
        var absent = Guid.NewGuid();
        var (mapping, rules) = CsvSettings(operating.Id, absent, targetKind);
        var db = setup.ServiceProvider.GetRequiredService<AppDbContext>();
        var stored = await db.DataSetSources.SingleAsync(s => s.Id == source.Id);
        stored.SetMaterialization(union.Id, JsonSerializer.Serialize(mapping), JsonSerializer.Serialize(rules));
        await db.SaveChangesAsync();

        rules.Rules[Other].Add(another.Id);
        var edited = await svc.SetMaterializationAsync(source.Id, union.Id, mapping, rules, null, default);
        Assert.NotNull(edited);
        var copy = await svc.DuplicateSourceAsync(source.Id, "Копия с прежней ссылкой", default);
        Assert.NotNull(copy);
        Assert.Equal(edited.MaterializeMapping, copy.MaterializeMapping);
        Assert.Equal(rules.Rules[Other], copy.MaterializeDiscriminator!.Rules[Other]);
        if (targetKind == "rule") Assert.Equal([absent], copy.MaterializeDiscriminator.Rules[First]);

        var preview = await svc.MaterializePreviewAsync(copy.Id, 10, null, null, null, null, TestAccess.All, default);
        Assert.NotNull(preview);
        Assert.Null(preview.Error);
        Assert.Equal(Other, Assert.Single(preview.Variants!));

        var (newMapping, newRules) = CsvSettings(operating.Id, Guid.NewGuid(), targetKind);
        await Assert.ThrowsAsync<ConflictException>(() =>
            svc.SetMaterializationAsync(source.Id, union.Id, newMapping, newRules, null, default, edited.MaterializationVersion));
        if (targetKind == "rule")
        {
            rules.Rules.Remove(First);
            rules.Rules[Other].Add(absent);
        }
        else
        {
            mapping[Other] = mapping[First];
            mapping[First] = Payload;
        }
        await Assert.ThrowsAsync<ConflictException>(() =>
            svc.SetMaterializationAsync(source.Id, union.Id, mapping, rules, null, default, edited.MaterializationVersion));
        mapping[Other] = Payload;
        if (targetKind == "rule") rules.Rules[Other].Remove(absent);
        Assert.NotNull(await svc.SetMaterializationAsync(
            source.Id, union.Id, mapping, rules, null, default, edited.MaterializationVersion));
    }

    [Theory]
    [InlineData(true, "D")]
    [InlineData(false, "D")]
    [InlineData(true, "N")]
    [InlineData(false, "N")]
    public async Task Restore_ProtectsSystemSourceOfReplacedUnit(bool writeFirst, string format)
    {
        await host.ResetDatabaseAsync();
        using var setup = host.Services.CreateScope();
        var unit = await CreateTypeAsync(setup, CoreRecordTypes.UnitCode);
        var independent = await CreateTypeAsync(setup, "IndependentSource");
        var file = await DataSets(setup).CreateSystemFileAsync(new CreateSystemFileInput("System", null, null), default);
        var marker = SystemDataSets.ObjectsMarkerPrefix + unit.Id.ToString(format);
        ArrangeWrite(unit.Id, writeFirst, async ct =>
        {
            using var editor = host.Services.CreateScope();
            var svc = DataSets(editor);
            var input = new CreateSourceInput("Единицы", marker, null);
            if (!writeFirst)
            {
                await Assert.ThrowsAsync<ConflictException>(() => svc.CreateSourceAsync(file.Id, input, TestAccess.All, ct));
                var otherMarker = SystemDataSets.ObjectsMarkerPrefix + independent.Id.ToString(format);
                await svc.CreateSourceAsync(file.Id, new CreateSourceInput("Соседний источник", otherMarker, null),
                    TestAccess.All, ct);
                return;
            }
            var source = await svc.CreateSourceAsync(file.Id, input, TestAccess.All, ct);
            var copy = await svc.DuplicateSourceAsync(source.Id, "Копия единиц", ct);
            Assert.Equal(marker, copy?.SheetOrPath);
            Assert.NotNull(await svc.PreviewSourceAsync(source.Id, 20, TestAccess.All, ct));
        });
        var (report, replacement) = await RestoreNamesakeAsync(setup, unit);
        await AssertResultAsync(setup, report, unit.Id, replacement, writeFirst ? "dataset_sources.SheetOrPath" : null);
        var db = setup.ServiceProvider.GetRequiredService<AppDbContext>();
        var stored = await db.DataSetSources.Where(s => s.FileId == file.Id).Select(s => s.SheetOrPath).ToListAsync();
        if (writeFirst) Assert.Equal([marker, marker], stored);
        else Assert.Equal(SystemDataSets.ObjectsMarkerPrefix + independent.Id.ToString(format), Assert.Single(stored));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task CopyAndEditRecheckConfigurationAndVersionAfterTakingTypeLocks(bool duplicate, bool processingOnly)
    {
        await host.ResetDatabaseAsync();
        using var setup = host.Services.CreateScope();
        var row = await CreateTypeAsync(setup, "CsvRow");
        var svc = DataSets(setup);
        var source = await CreateCsvAsync(svc, "CsvRow");
        var first = await svc.SetMaterializationAsync(source.Id, row.Id, new() { ["Value"] = Payload }, null, null, default);
        Assert.NotNull(first);
        host.BeforeTypeDelete.TypeId = row.Id;
        host.BeforeTypeDelete.BeforeReferenceLock = async ct =>
        {
            using var editor = host.Services.CreateScope();
            if (processingOnly)
            {
                using var sort = JsonDocument.Parse("""[{"column":"Type","direction":"desc"}]""");
                var changed = await DataSets(editor).SetSourceProcessingAsync(source.Id,
                    new SetSourceProcessingInput { SortSpec = ProcessingPart.Of(sort.RootElement.Clone()) }, TestAccess.All, ct);
                Assert.NotNull(changed);
                Assert.NotEqual(first.MaterializationVersion, changed.MaterializationVersion);
            }
            else
                Assert.NotNull(await DataSets(editor).SetMaterializationAsync(
                    source.Id, row.Id, new() { ["Value"] = "Type" }, null, null, ct, first.MaterializationVersion));
        };
        if (duplicate)
            await Assert.ThrowsAsync<ConflictException>(() => svc.DuplicateSourceAsync(source.Id, "Устаревшая копия", default));
        else
            await Assert.ThrowsAsync<ConflictException>(() => svc.SetMaterializationAsync(
                source.Id, row.Id, new() { ["Value"] = processingOnly ? "Type" : Payload },
                null, null, default, first.MaterializationVersion));
        Assert.Null(host.BeforeTypeDelete.BeforeReferenceLock);
        var db = setup.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.DataSetSources.AnyAsync(s => s.Name == "Устаревшая копия"));
        var stored = await db.DataSetSources.AsNoTracking().SingleAsync(s => s.Id == source.Id);
        Assert.Equal(processingOnly ? Payload : "Type",
            JsonSerializer.Deserialize<Dictionary<string, string>>(stored.MaterializeMapping!)!["Value"]);
        if (processingOnly) Assert.NotNull(stored.SortSpec);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PdfTableProjectionKeepsItsMaterializeTypeAcrossRestore(bool writeFirst)
    {
        await host.ResetDatabaseAsync();
        using var setup = host.Services.CreateScope();
        var target = await CreateTypeAsync(setup, "PdfTableTarget", schema:
            $$"""{"tags":["{{FunctionalTag.GostDocSpecification}}"],"fields":[{"key":"Поз","type":"string"}]}""");
        var groupId = Guid.NewGuid();
        var file = DataSetFile.Create("Альбом", DataSetFormat.Pdf, "source-test.pdf", CatalogScope.System, null);
        file.SetPreprocessingProfile(PdfProfiles.GostTitleBlock);
        file.SetGrouping(JsonSerializer.Serialize(new GostGroupingData([
            new GostGroupingGroup(GostGroupKind.Document, "A", "Спецификация", [], Tags: [FunctionalTag.GostDocSpecification],
                Id: groupId, TableData: """[{"Поз":"1"}]""", TableColumns: """[{"name":"Поз"}]"""),
        ], ManuallyEdited: false)));
        var db = setup.ServiceProvider.GetRequiredService<AppDbContext>();
        db.DataSetFiles.Add(file);
        await db.SaveChangesAsync();

        ArrangeWrite(target.Id, writeFirst, async ct =>
        {
            using var editor = host.Services.CreateScope();
            var input = new CreateSourceInput("Таблица", PdfProfiles.GostTableMarkerPrefix + groupId, null);
            var svc = DataSets(editor);
            if (writeFirst)
                Assert.Equal(target.Id, (await svc.CreateSourceAsync(file.Id, input, TestAccess.All, ct)).MaterializeTypeId);
            else
                await Assert.ThrowsAsync<ConflictException>(() => svc.CreateSourceAsync(file.Id, input, TestAccess.All, ct));
        });
        var (report, _) = await RestoreNamesakeAsync(setup, target);
        Assert.Equal(!writeFirst, report.Success);
        if (writeFirst) Assert.Contains(report.Warnings, warning => warning.Contains("dataset_sources.MaterializeTypeId"));
        Assert.Equal(writeFirst ? 1 : 0, await db.DataSetSources.CountAsync(s => s.FileId == file.Id));
    }

    private static IDataSetService DataSets(IServiceScope scope) => scope.ServiceProvider.GetRequiredService<IDataSetService>();

    private static async Task<DataSetSourceDto> CreateCsvAsync(IDataSetService svc, params string[] codes)
    {
        var rows = string.Join("\n", codes.Select(code => $"{code},строка"));
        var file = await svc.UploadFileAsync(new UploadFileInput(
            Encoding.UTF8.GetBytes($"Type,{Payload}\n{rows}\n"), "restore.csv", "text/csv", "Данные", "System", null), default);
        var candidate = Assert.Single(await svc.DetectSourceCandidatesAsync(file.Id, TestAccess.All, default));
        return await svc.CreateSourceAsync(file.Id, new CreateSourceInput("CSV", candidate.SheetOrPath, null), TestAccess.All, default);
    }

    private static (Dictionary<string, string> Mapping, MaterializeDiscriminatorConfig Rules) CsvSettings(
        Guid working, Guid? target, string targetKind)
    {
        var mapping = new Dictionary<string, string> { [First] = Payload, [Other] = Payload };
        var rules = new MaterializeDiscriminatorConfig("Type", MaterializeDiscriminatorConfig.ByTypeCode,
            new() { [Other] = [working] });
        if (target is not { } id) return (mapping, rules);
        if (targetKind == "rule") rules.Rules[First] = [id];
        else
        {
            var inner = targetKind == "ref"
                ? DataSetMappingValue.RefPrefix + JsonSerializer.Serialize(new DataSetRefMapping(Payload, null, id))
                : Inline(id, Payload);
            mapping[First] = Inline(Guid.Empty, Inline(Guid.Empty, inner));
        }
        return (mapping, rules);
    }

    private static string Inline(Guid typeId, string value) => DataSetMappingValue.InlinePrefix
        + JsonSerializer.Serialize(new DataSetInlineMapping(typeId, new() { ["Nested"] = value }));
}
