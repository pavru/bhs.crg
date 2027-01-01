using System.IO.Compression;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Application.Backup;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Schema;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

/// <summary>
/// Копия, снятая до появления ролей справочников, разворачивается СО справочниками (issue #1101).
///
/// <para>Код находит организации и номенклатуру по ролям. Старая копия ролей не несёт — и без
/// этого правила восстановленная установка поднялась бы зелёной, а каждый счёт в ней остался бы без
/// поставщика: ни одного отказа при восстановлении, ни одного при старте.</para>
/// </summary>
public partial class BackupServiceTests
{
    private const string LegacyOrganization =
        """{"fields":[{"key":"Наименование","type":"complex"},{"key":"ИНН","type":"primitive"}]}""";

    private static BackupDocumentType LegacyType(string code, string schema) =>
        new(Guid.NewGuid(), code, code, "Composite", null, false,
            JsonDocument.Parse(schema).RootElement.Clone(), JsonDocument.Parse("{}").RootElement.Clone(),
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, Module: "core");

    private async Task<JsonElement> SchemaOfAsync(string code)
    {
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return (await db.DocumentTypes.AsNoTracking().SingleAsync(t => t.Code == code)).Schema.RootElement.Clone();
    }

    [Theory]
    [InlineData("root", "ambiguous", true)]
    [InlineData("root", "exact", true)]
    [InlineData("root", "closed-exact", true)]
    [InlineData("inherited", "ambiguous", true)]
    [InlineData("inherited", "exact", true)]
    [InlineData("local", "ambiguous", true)]
    [InlineData("local", "exact", true)]
    [InlineData("local", "closed-exact", true)]
    [InlineData("root", "closed-exact", false)]
    public async Task RestoredTextUnitsExplainCandidateRoot(string fieldLocation, string unitRoot, bool canEditUnits)
    {
        const string empty = """{"fields":[]}""";
        const string ambiguity = "Нет однозначного корня справочника единиц измерения.";
        const string unavailable = "Системный справочник единиц ещё не готов.";
        const string reconciliation = "требуется сверка со справочником.";
        const string textFields = """[{"key":"ЕдиницаИзмерения","type":"string"}]""";
        var material = LegacyType(CoreRecordTypes.NomenclatureCode, $$"""
            {"tags":["role.nomenclature"],"fields":{{(fieldLocation == "local" ? "[]" : textFields)}}}
            """);
        var subtype = LegacyType("MaterialSubtype", fieldLocation == "local" ? $$"""{"fields":{{textFields}}}""" : empty)
            with { ParentId = material.Id };
        var lower = LegacyType(CoreRecordTypes.UnitCode.ToLowerInvariant(), empty);
        var upper = LegacyType(CoreRecordTypes.UnitCode.ToUpperInvariant(), empty) with
        {
            Name = "Закрытый справочник единиц",
            Visibility = "Closed",
        };
        var exact = LegacyType(CoreRecordTypes.UnitCode, empty) with
        {
            Name = "Справочник с точным кодом",
            Visibility = unitRoot == "closed-exact" ? "Closed" : "Shared",
        };
        var time = DateTimeOffset.UtcNow;
        var row = new BackupCommonDataEntry(Guid.NewGuid(), "Материал", fieldLocation == "root" ? material.Id : subtype.Id,
            JsonSerializer.SerializeToElement(new { ЕдиницаИзмерения = "шт." }), "System", null, time, time);
        var alternate = new BackupCommonDataEntry(Guid.NewGuid(), "Прежняя единица", lower.Id,
            JsonSerializer.SerializeToElement(new { }), "System", null, time, time, ["шт."]);
        var unit = alternate with { Id = Guid.NewGuid(), CompositeTypeId = exact.Id, DisplayName = "Точная единица" };
        var hiddenUnit = alternate with { Id = Guid.NewGuid(), CompositeTypeId = upper.Id, DisplayName = "Закрытая единица" };
        var hasExactRoot = unitRoot != "ambiguous";
        var report = await ImportManifestZipAsync(ManifestWith(hasExactRoot
            ? [material, subtype, lower, upper, exact] : [material, subtype, lower, upper]) with
        {
            KnowsDirectoryRoles = true,
            CommonDataEntries = hasExactRoot ? [row, alternate, hiddenUnit, unit] : [row, alternate, hiddenUnit],
        });
        Assert.True(report.Success, string.Join(" | ", report.Warnings));

        string[] permissions = [CorePermissions.TypesEdit, CorePermissions.CatalogRead, CorePermissions.CatalogEdit];
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture,
            canEditUnits ? [.. permissions, CorePermissions.UnitsEdit] : permissions);
        using var response = await editor.GetAsync("/api/document-types/core-catalog-transition/nomenclature");
        response.EnsureSuccessStatusCode();
        var proposal = (await response.Content.ReadFromJsonAsync<CoreCatalogTransition>())!;
        Assert.Equal(material.Id, proposal.RootId);
        var canSelect = unitRoot == "exact" && canEditUnits;
        Assert.Equal(canSelect, proposal.CanSelectUnits);
        var group = Assert.Single(proposal.Groups);
        var card = Assert.Single(group.Cards);
        Assert.Equal(row.Id, card.Id);
        Assert.Equal(row.CompositeTypeId, card.TypeId);
        Assert.Equal(CoreRecordTypes.UnitCode, card.Field);
        Assert.NotNull(proposal.Reason);
        Assert.Equal(2, proposal.Reason.ToLowerInvariant().Split(reconciliation).Length);
        Assert.Equal(canSelect ? "unique" : "unavailable", group.State);
        Assert.Equal(canSelect ? [unit.Id] : Array.Empty<Guid>(), group.Candidates.Select(candidate => candidate.Id));

        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(upper.Code, body, StringComparison.Ordinal);
        Assert.All(new[] { upper.Id.ToString(), upper.Name, hiddenUnit.Id.ToString(), hiddenUnit.DisplayName },
            detail => Assert.DoesNotContain(detail, body, StringComparison.OrdinalIgnoreCase));
        if (unitRoot == "closed-exact")
            Assert.All(new[] { exact.Id.ToString(), exact.Name, unit.Id.ToString(), unit.DisplayName },
                detail => Assert.DoesNotContain(detail, body, StringComparison.OrdinalIgnoreCase));

        Assert.Equal(unitRoot == "ambiguous" ? 2 : 1, proposal.Reason.Split(ambiguity).Length);
        Assert.Equal(unitRoot == "closed-exact" && canEditUnits ? 2 : 1, proposal.Reason.Split(unavailable).Length);
    }

    [Fact]
    public async Task Копия_прежней_версии_получает_роли_справочников_и_тэги_полей()
    {
        // Признака в манифесте нет — так выглядит копия, снятая до переноса.
        var report = await ImportManifestAsync(ManifestWith(
        [
            LegacyType("Организация", LegacyOrganization),
            LegacyType("Номенклатура", """{"fields":[]}"""),
        ]));

        var organization = await SchemaOfAsync("Организация");
        Assert.Equal(FunctionalTag.RoleOrganization, organization.GetProperty("tags")[0].GetString());
        Assert.Equal(FunctionalTag.OrgName, organization.GetProperty("fields")[0].GetProperty("tags")[0].GetString());
        Assert.Equal(FunctionalTag.OrgTaxId, organization.GetProperty("fields")[1].GetProperty("tags")[0].GetString());
        Assert.Equal(FunctionalTag.RoleNomenclature,
            (await SchemaOfAsync("Номенклатура")).GetProperty("tags")[0].GetString());

        // И об этом сказано: роли назначены не человеком, их стоит проверить.
        Assert.Contains(report.Warnings, w => w.Contains("ролей справочников") && w.Contains("«Организация»"));

        // Главное — справочник после восстановления НАХОДИТСЯ тем же расчётом, которым его ищет порт.
        using var scope = fixture.Services.CreateScope();
        var all = await scope.ServiceProvider.GetRequiredService<AppDbContext>().DocumentTypes.AsNoTracking().ToListAsync();
        var tags = scope.ServiceProvider.GetRequiredService<TagCatalog>();
        var role = RoleResolution.Role(FunctionalTag.RoleOrganization, all);
        Assert.Equal("Организация", role.Root!.Code);
        Assert.Equal("ИНН", RoleResolution.Field(role, tags.Find(FunctionalTag.OrgTaxId)!, all).Key);
    }

    /// <summary>
    /// Копия, снятая ПОСЛЕ переноса, берётся как есть: снятая в ней роль — решение администратора, и
    /// возвращать её восстановлением значило бы отменить его молча.
    /// </summary>
    [Fact]
    public async Task Копия_знающая_о_ролях_берётся_как_есть()
    {
        var report = await ImportManifestAsync(ManifestWith(
            [LegacyType("Организация", LegacyOrganization)]) with { KnowsDirectoryRoles = true });

        var organization = await SchemaOfAsync("Организация");
        Assert.False(organization.TryGetProperty("tags", out _));
        Assert.False(organization.GetProperty("fields")[1].TryGetProperty("tags", out _));
        Assert.DoesNotContain(report.Warnings, w => w.Contains("ролей справочников"));
    }

    /// <summary>
    /// Роль занята типом, который уже живёт в системе, — прежний тип из копии её не получает: копию
    /// разворачивают и поверх работающей установки.
    /// </summary>
    [Fact]
    public async Task Роль_занятую_в_живой_системе_копия_прежней_версии_не_переставляет()
    {
        await fixture.ResetDatabaseAsync();
        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.DocumentTypes.Add(Domain.Documents.DocumentType.Restore(
                Guid.NewGuid(), "Контрагент", "Контрагент", Domain.Documents.DocumentTypeKind.Composite, null,
                JsonDocument.Parse($$"""{"tags":["{{FunctionalTag.RoleOrganization}}"],"fields":[]}"""),
                JsonDocument.Parse("{}"), false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, false));
            await db.SaveChangesAsync();
        }

        await ImportManifestZipAsync(ManifestWith([LegacyType("Организация", LegacyOrganization)]));

        Assert.False((await SchemaOfAsync("Организация")).TryGetProperty("tags", out _));
        Assert.Equal(FunctionalTag.RoleOrganization, (await SchemaOfAsync("Контрагент")).GetProperty("tags")[0].GetString());
    }

    /// <summary>
    /// Отчёт не молчит, когда справочника после восстановления НЕТ (ревью PR #1317): правило ничего
    /// не назначило — типа с прежним кодом в копии не оказалось. Молчание здесь и было бы «поднялась
    /// зелёной и без справочников».
    /// </summary>
    [Fact]
    public async Task Копия_прежней_версии_без_типа_организаций_говорит_что_роль_не_назначена()
    {
        await fixture.ResetDatabaseAsync();

        var result = await ImportManifestZipAsync(ManifestWith([LegacyType("Контрагент", LegacyOrganization)]));

        Assert.Contains(result.Warnings, w =>
            w.Contains(FunctionalTag.RoleOrganization) && w.Contains("не назначена ни одному типу"));
    }

    /// <summary>Новая копия поверх живой системы: роль несут два типа — и отчёт называет обоих.</summary>
    [Fact]
    public async Task Два_носителя_роли_после_восстановления_названы_в_отчёте()
    {
        await fixture.ResetDatabaseAsync();
        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.DocumentTypes.Add(Domain.Documents.DocumentType.Restore(
                Guid.NewGuid(), "Контрагент", "Контрагент", Domain.Documents.DocumentTypeKind.Composite, null,
                JsonDocument.Parse($$"""{"tags":["{{FunctionalTag.RoleOrganization}}"],"fields":[]}"""),
                JsonDocument.Parse("{}"), false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, false));
            await db.SaveChangesAsync();
        }

        var result = await ImportManifestZipAsync(ManifestWith(
            [LegacyType("Организация", $$"""{"tags":["{{FunctionalTag.RoleOrganization}}"],"fields":[]}""")])
            with { KnowsDirectoryRoles = true });

        Assert.Contains(result.Warnings, w =>
            w.Contains("несут несколько типов") && w.Contains("«Контрагент»") && w.Contains("«Организация»"));
    }

    [Fact]
    public async Task RestoredNomenclatureRoleConflictKeepsWorkRowsAndUnitCandidatesSeparate()
    {
        const string empty = """{"fields":[]}""";
        var materialSchema = $$"""{"tags":["{{FunctionalTag.RoleNomenclature}}"],"fields":[]}""";
        var units = LegacyType(CoreRecordTypes.UnitCode, empty);
        var unitSubtype = LegacyType("UnitSubtype", empty) with { ParentId = units.Id };
        var work = LegacyType(CoreRecordTypes.WorkTypeCode, """{"fields":[{"key":"ЕдиницаИзмерения","type":"string"}]}""");
        var materialUnderUnits = LegacyType("MaterialsBelowUnits", materialSchema) with { ParentId = units.Id };
        var materialUnderWork = LegacyType("MaterialsBelowWorkTypes", materialSchema) with { ParentId = work.Id };
        var now = DateTimeOffset.UtcNow;
        var unitId = Guid.NewGuid();
        var workId = Guid.NewGuid();
        var textUnit = JsonSerializer.SerializeToElement(new { ЕдиницаИзмерения = "шт." });

        var result = await ImportManifestZipAsync(ManifestWith([units, unitSubtype, work, materialUnderUnits, materialUnderWork]) with
        {
            KnowsDirectoryRoles = true,
            CommonDataEntries =
            [
                new(unitId, "Штука", unitSubtype.Id, JsonSerializer.SerializeToElement(new { }),
                    "System", null, now, now, ["шт."]),
                new(workId, "Вид работы", work.Id, textUnit, "System", null, now, now),
                new(Guid.NewGuid(), "Материал под единицами", materialUnderUnits.Id, JsonSerializer.SerializeToElement(new { }),
                    "System", null, now, now, ["шт."]),
                new(Guid.NewGuid(), "Материал под видами работ", materialUnderWork.Id, textUnit, "System", null, now, now),
            ],
        });
        Assert.True(result.Success, string.Join(" | ", result.Warnings));
        Assert.Contains(result.Warnings, warning =>
            warning.Contains(FunctionalTag.RoleNomenclature) && warning.Contains("несут несколько типов"));

        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesEdit, CorePermissions.CatalogRead,
            CorePermissions.CatalogEdit, CorePermissions.WorkTypesEdit, CorePermissions.UnitsEdit);
        const string transition = "/api/document-types/core-catalog-transition/";
        var preview = (await editor.GetFromJsonAsync<CoreCatalogTransition>(transition + "work-types"))!;
        var group = Assert.Single(preview.Groups);
        Assert.Equal(workId, Assert.Single(group.Cards).Id);
        Assert.Equal("unique", group.State);
        Assert.Equal(unitId, Assert.Single(group.Candidates).Id);

        var nomenclature = (await editor.GetFromJsonAsync<CoreCatalogTransition>(transition + "nomenclature"))!;
        Assert.Null(nomenclature.RootId);
        Assert.Empty(nomenclature.Groups);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestoredNomenclatureSubtypesCannotBecomeUnitRoot(bool hasCompatibleRoot)
    {
        const string empty = """{"fields":[]}""";
        var materialSchema = $$"""{"tags":["{{FunctionalTag.RoleNomenclature}}"],"fields":[]}""";
        var compatible = LegacyType(CoreRecordTypes.UnitCode.ToLowerInvariant(), empty);
        var materials = LegacyType("MaterialsWithNestedUnits", materialSchema) with
        {
            ParentId = hasCompatibleRoot ? compatible.Id : null,
        };
        var nestedUnits = LegacyType(CoreRecordTypes.UnitCode, empty) with { ParentId = materials.Id };
        var work = LegacyType(CoreRecordTypes.WorkTypeCode,
            """{"fields":[{"key":"ЕдиницаИзмерения","type":"string"}]}""");
        var otherMaterials = LegacyType("OtherMaterials", materialSchema) with { ParentId = work.Id };
        var otherNestedUnits = LegacyType(CoreRecordTypes.UnitCode.ToUpperInvariant(), empty) with { ParentId = otherMaterials.Id };
        var now = DateTimeOffset.UtcNow;
        var unitId = Guid.NewGuid();
        var workId = Guid.NewGuid();
        var textUnit = JsonSerializer.SerializeToElement(new { ЕдиницаИзмерения = "шт." });
        var types = new List<BackupDocumentType> { materials, nestedUnits, work, otherMaterials, otherNestedUnits };
        var cards = new List<BackupCommonDataEntry>
        {
            new(workId, "Вид работы", work.Id, textUnit, "System", null, now, now),
            new(Guid.NewGuid(), "Материал в первом подтипе", nestedUnits.Id, textUnit, "System", null, now, now, ["шт."]),
            new(Guid.NewGuid(), "Материал во втором подтипе", otherNestedUnits.Id, textUnit, "System", null, now, now, ["шт."]),
        };
        if (hasCompatibleRoot)
        {
            types.Add(compatible);
            cards.Add(new(unitId, "Штука", compatible.Id, JsonSerializer.SerializeToElement(new { }),
                "System", null, now, now, ["шт."]));
        }

        var report = await ImportManifestZipAsync(ManifestWith([.. types]) with
        {
            KnowsDirectoryRoles = true,
            CommonDataEntries = [.. cards],
        });
        Assert.True(report.Success, string.Join(" | ", report.Warnings));
        Assert.Contains(report.Warnings, warning =>
            warning.Contains(FunctionalTag.RoleNomenclature) && warning.Contains("несут несколько типов"));

        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesEdit,
            CorePermissions.CatalogRead, CorePermissions.WorkTypesEdit, CorePermissions.UnitsEdit);
        var preview = (await editor.GetFromJsonAsync<CoreCatalogTransition>(
            "/api/document-types/core-catalog-transition/work-types"))!;
        var group = Assert.Single(preview.Groups);
        Assert.Equal(workId, Assert.Single(group.Cards).Id);
        Assert.Equal(hasCompatibleRoot, preview.CanSelectUnits);
        Assert.Equal(hasCompatibleRoot ? "unique" : "unavailable", group.State);
        Assert.Equal(hasCompatibleRoot ? [unitId] : Array.Empty<Guid>(), group.Candidates.Select(candidate => candidate.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestoredNomenclatureWithRemovedRoleKeepsRowsAndExcludesMaterialsFromUnits(bool hasCompatibleRoot)
    {
        const string textSchema = """{"fields":[{"key":"ЕдиницаИзмерения","type":"string"}]}""";
        const string empty = """{"fields":[]}""";
        var materials = LegacyType(CoreRecordTypes.NomenclatureCode, textSchema);
        var materialSubtype = LegacyType(CoreRecordTypes.UnitCode, empty) with { ParentId = materials.Id };
        var work = LegacyType(CoreRecordTypes.WorkTypeCode, textSchema);
        var compatible = LegacyType(CoreRecordTypes.UnitCode.ToLowerInvariant(), empty);
        var now = DateTimeOffset.UtcNow;
        var textUnit = JsonSerializer.SerializeToElement(new { ЕдиницаИзмерения = "шт." });
        var materialRow = new BackupCommonDataEntry(Guid.NewGuid(), "Материал", materialSubtype.Id,
            textUnit, "System", null, now, now, ["шт."]);
        var workRow = new BackupCommonDataEntry(Guid.NewGuid(), "Вид работы", work.Id,
            textUnit, "System", null, now, now);
        var unit = new BackupCommonDataEntry(Guid.NewGuid(), "Штука", compatible.Id,
            JsonSerializer.SerializeToElement(new { }), "System", null, now, now, ["шт."]);

        var manifest = ManifestWith(hasCompatibleRoot
            ? [materials, materialSubtype, work, compatible] : [materials, materialSubtype, work]) with
        {
            KnowsDirectoryRoles = true,
            CommonDataEntries = hasCompatibleRoot ? [materialRow, workRow, unit] : [materialRow, workRow],
        };
        var report = await ImportManifestZipAsync(manifest);
        Assert.True(report.Success, string.Join(" | ", report.Warnings));
        Assert.False((await SchemaOfAsync(materials.Code)).TryGetProperty("tags", out _));

        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesEdit,
            CorePermissions.CatalogRead, CorePermissions.CatalogEdit, CorePermissions.WorkTypesEdit, CorePermissions.UnitsEdit);
        const string transition = "/api/document-types/core-catalog-transition/";
        var nomenclature = (await editor.GetFromJsonAsync<CoreCatalogTransition>(transition + "nomenclature"))!;
        var workTypes = (await editor.GetFromJsonAsync<CoreCatalogTransition>(transition + "work-types"))!;

        Assert.Equal(materials.Id, nomenclature.RootId);
        Assert.Equal(work.Id, workTypes.RootId);
        AssertPreview(nomenclature, materialRow.Id);
        AssertPreview(workTypes, workRow.Id);

        void AssertPreview(CoreCatalogTransition preview, Guid rowId)
        {
            const string unavailable = "Системный справочник единиц ещё не готов.";
            var group = Assert.Single(preview.Groups);
            Assert.Equal(rowId, Assert.Single(group.Cards).Id);
            Assert.Equal(hasCompatibleRoot, preview.CanSelectUnits);
            Assert.Equal(hasCompatibleRoot ? "unique" : "unavailable", group.State);
            Assert.Equal(hasCompatibleRoot ? [unit.Id] : Array.Empty<Guid>(), group.Candidates.Select(candidate => candidate.Id));
            Assert.NotNull(preview.Reason);
            Assert.Contains("Требуется сверка со справочником.", preview.Reason);
            Assert.Equal(hasCompatibleRoot ? 1 : 2, preview.Reason.Split(unavailable).Length);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestoredAmbiguousUnitRootsAreReportedWithoutClosedDetails(bool closedRoot)
    {
        const string empty = """{"fields":[]}""";
        var material = LegacyType(CoreRecordTypes.NomenclatureCode,
            """{"tags":["role.nomenclature"],"fields":[]}""");
        var lower = LegacyType(CoreRecordTypes.UnitCode.ToLowerInvariant(), empty);
        var upper = LegacyType(CoreRecordTypes.UnitCode.ToUpperInvariant(), empty) with
        {
            Name = "Второй справочник единиц",
            Visibility = closedRoot ? "Closed" : "Shared",
        };
        var report = await ImportManifestZipAsync(ManifestWith([material, lower, upper]) with { KnowsDirectoryRoles = true });
        Assert.True(report.Success, string.Join(" | ", report.Warnings));
        Assert.Empty((await SchemaOfAsync(material.Code)).GetProperty("fields").EnumerateArray());

        var inventory = await new WorkTypeSeed(fixture).SendAsync(new CoreCatalogInventoryQuery());
        var materialInventory = Assert.Single(inventory, row => row.Catalog == material.Code);
        Assert.Equal("Нет однозначного корня справочника единиц измерения.", materialInventory.Reason);

        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesEdit,
            CorePermissions.CatalogRead, CorePermissions.CatalogEdit, CorePermissions.UnitsEdit);
        using var response = await editor.GetAsync("/api/document-types/core-catalog-transition/nomenclature");
        response.EnsureSuccessStatusCode();
        var proposal = (await response.Content.ReadFromJsonAsync<CoreCatalogTransition>())!;
        Assert.Equal(material.Id, proposal.RootId);
        Assert.Equal(materialInventory.Reason, proposal.Reason);
        Assert.False(proposal.CanSelectUnits);
        Assert.Empty(proposal.Groups);
        if (closedRoot)
        {
            var body = await response.Content.ReadAsStringAsync();
            foreach (var detail in new[] { upper.Id.ToString(), upper.Code, upper.Name })
                Assert.DoesNotContain(detail, body, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task Новая_копия_говорит_что_знает_о_ролях()
    {
        using var scope = fixture.Services.CreateScope();
        var (zipStream, _) = await Backup(scope).ExportAsync(BackupScope.Configuration);
        await using var handle = zipStream;
        using var zip = new ZipArchive(zipStream, ZipArchiveMode.Read);
        await using var entry = zip.GetEntry("manifest.json")!.Open();
        var manifest = (await JsonSerializer.DeserializeAsync<BackupManifest>(entry))!;

        Assert.True(manifest.KnowsDirectoryRoles);
    }
}
