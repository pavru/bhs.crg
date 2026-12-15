using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using BHS.CRG.Application.Backup;
using BHS.CRG.Application.DataSets;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.DataSets;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Schema;
using BHS.CRG.Infrastructure.Persistence;
using Mediator;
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

    [Fact]
    public async Task Restore_RejectsReplacingEmptyLocalCatalogWithExtension()
    {
        using var scope = fixture.Services.CreateScope();
        var m = scope.ServiceProvider.GetRequiredService<IMediator>();
        var local = (await m.Send(new ProjectModuleTypeCommand(CoreRecordTypes.Unit)))!;
        var schema = JsonNode.Parse(local.Schema.RootElement.GetRawText())!;
        schema["fields"]!.AsArray().Add(new JsonObject { ["key"] = "Разрядность", ["type"] = "number" });
        // Записываем схему как при первоначальном импорте, без записи о ручной правке в журнале.
        var imported = LegacyType(local.Code, schema.ToJsonString()) with
        {
            Id = local.Id, Name = local.Name, EditLevel = local.EditLevel.ToString()
        };
        Assert.True((await ImportManifestZipAsync(ManifestWith([imported]))).Success);
        using var project = fixture.Services.CreateScope();
        var dependent = await project.ServiceProvider.GetRequiredService<IMediator>()
            .Send(new ProjectModuleTypeCommand(CoreRecordTypes.WorkType));
        Assert.NotNull(dependent);
        var foreign = LegacyType(local.Code, """{"fields":[]}""");

        var report = await ImportManifestZipAsync(ManifestWith([foreign]));

        Assert.False(report.Success);
        Assert.Contains(report.Warnings, warning => warning.Contains("местная схема отличается от заводской"));
        using var verify = fixture.Services.CreateScope();
        var db = verify.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.DocumentTypes.AnyAsync(type => type.Id == foreign.Id));
        var restored = await db.DocumentTypes.AsNoTracking().SingleAsync(type => type.Id == local.Id);
        Assert.Contains(DocumentTypeSchemaReader.OwnFields(restored.Schema), field => field.Key == "Разрядность");
        Assert.True(await db.DocumentTypes.AnyAsync(type => type.Id == dependent.Id));
    }

    [Fact]
    public async Task Restore_GroupEditOnPreviouslyReadTypeKeepsImportedSchema()
    {
        using var edit = fixture.Services.CreateScope();
        var m = edit.ServiceProvider.GetRequiredService<IMediator>();
        var local = (await m.Send(new ProjectModuleTypeCommand(CoreRecordTypes.Unit)))!;
        var form = await m.Send(new CreateDocumentTypeCommand("Форма", "Форма", DocumentTypeKind.Composite, null,
            JsonDocument.Parse($$"""{"fields":[{"key":"Ед","type":"complex","typeId":"{{local.Id}}"}]}"""), "core"));
        var units = LegacyType(CoreRecordTypes.UnitCode, """{"fields":[]}""");
        var restoredForm = LegacyType(form.Code, """{"fields":[{"key":"Примечание","type":"string"}]}""") with { Id = form.Id };

        // Редактор уже отслеживает форму со старой ссылкой, импорт работает в отдельном контексте.
        var report = await ImportManifestZipAsync(ManifestWith([units, restoredForm]));
        Assert.True(report.Success, string.Join("; ", report.Warnings));
        var saved = await m.Send(new SetDocumentTypeGroupCommand(form.Id, "Новая группа"));
        Assert.Equal("Новая группа", saved.Group);
        Assert.True(JsonElement.DeepEquals(restoredForm.Schema, saved.Schema.RootElement));
        Assert.True(JsonElement.DeepEquals(restoredForm.Schema, await SchemaOfAsync(form.Code)));
    }

    [Theory]
    [InlineData("D")]
    [InlineData("N")]
    public async Task Restore_ProtectsSystemSourceOfReplacedUnit(string format)
    {
        using var scope = fixture.Services.CreateScope();
        var m = scope.ServiceProvider.GetRequiredService<IMediator>();
        var local = (await m.Send(new ProjectModuleTypeCommand(CoreRecordTypes.Unit)))!;
        var datasets = scope.ServiceProvider.GetRequiredService<IDataSetService>();
        var file = await datasets.CreateSystemFileAsync(new CreateSystemFileInput("System", null, null), default);
        var marker = SystemDataSets.ObjectsMarkerPrefix + local.Id.ToString(format);
        var source = await datasets.CreateSourceAsync(file.Id, new CreateSourceInput("Единицы", marker, null),
            TestAccess.All, default);
        var before = await datasets.PreviewSourceAsync(source.Id, 20, TestAccess.All, default);
        Assert.NotNull(before);

        var report = await ImportManifestZipAsync(ManifestWith([LegacyType(CoreRecordTypes.UnitCode, """{"fields":[]}""")]));

        Assert.False(report.Success);
        Assert.Contains(report.Warnings, warning => warning.Contains("dataset_sources.SheetOrPath"));
        using var read = fixture.Services.CreateScope();
        var after = await read.ServiceProvider.GetRequiredService<IDataSetService>()
            .PreviewSourceAsync(source.Id, 20, TestAccess.All, default);
        Assert.NotNull(after);
        Assert.Equal(before.Columns, after.Columns);
    }

    [Fact]
    public async Task Restore_RejectsCompactReferenceToReplacedUnitInIncomingSchema()
    {
        using var scope = fixture.Services.CreateScope();
        var m = scope.ServiceProvider.GetRequiredService<IMediator>();
        var local = (await m.Send(new ProjectModuleTypeCommand(CoreRecordTypes.Unit)))!;
        var units = LegacyType(CoreRecordTypes.UnitCode, """{"fields":[]}""");
        var form = LegacyType("ФормаИзКопии", $$"""
            {"fields":[{"key":"Ед","type":"complex","typeId":"{{local.Id:N}}"}]}
            """);

        var report = await ImportManifestZipAsync(ManifestWith([units, form]));

        Assert.False(report.Success);
        Assert.Contains(report.Warnings, warning => warning.Contains("схема типа из копии"));
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.True(await db.DocumentTypes.AnyAsync(type => type.Id == local.Id));
        Assert.False(await db.DocumentTypes.AnyAsync(type => type.Id == form.Id || type.Id == units.Id));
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
