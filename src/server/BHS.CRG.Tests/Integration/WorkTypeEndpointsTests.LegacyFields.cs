using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using IModuleWorkTypes = BHS.CRG.Modules.Ports.IModuleWorkTypes;

namespace BHS.CRG.Tests.Integration;

public partial class WorkTypeEndpointsTests
{
    [Fact]
    public async Task CatalogProjectionKeepsTheSavedUnitTargetAfterAnExactRootAppears()
    {
        var code = CoreRecordTypes.UnitCode;
        var earlier = await seed.TypeAsync(code.ToLowerInvariant(), "Прежние единицы");
        var metre = await seed.RecordAsync(earlier.Id, "м");
        var work = await seed.TypeAsync(CoreRecordTypes.WorkTypeCode, "Прежние виды работ", $$"""
            {"fields":[{"key":"Код","type":"string","tags":["identity:1"]},
              {"key":"Наименование","type":"string","tags":["identity:2"]},
              {"key":"ЕдиницаИзмерения","type":"complex","typeId":"{{earlier.Id}}"}]}
            """);
        var row = await seed.RecordAsync(work.Id, "Монтаж", WorkTypeSeed.WorkTypeData("01", "Монтаж", metre));
        var exact = await seed.TypeAsync(code, "Точные единицы");
        Assert.Null((await seed.SendAsync(new ProjectCoreCatalogCommand(CoreRecordTypes.Unit))).Reason);
        var inventory = await seed.SendAsync(new CoreCatalogInventoryQuery());
        Assert.Equal(exact.Id, Assert.Single(inventory, item => item.Catalog == code).RootId);
        Assert.Null(Assert.Single(inventory, item => item.RootId == work.Id).Reason);
        Assert.Null((await seed.SendAsync(new ProjectCoreCatalogCommand(CoreRecordTypes.WorkType))).Reason);

        using var scope = fixture.Services.CreateScope();
        var projected = (await scope.ServiceProvider.GetRequiredService<IRepository<DocumentType>>().GetByIdAsync(work.Id))!;
        var field = Assert.Single(DocumentTypeSchemaReader.OwnFields(projected.Schema),
            field => field.Key == "ЕдиницаИзмерения");
        Assert.Equal(earlier.Id, field.TypeId);
        Assert.True(field.ReferenceOnly);
        var port = scope.ServiceProvider.GetRequiredService<IModuleWorkTypes>();
        var saved = Assert.Single((await port.GetAsync([row.Id]))!);
        Assert.Equal(((Guid?)metre.Id, "м"), (saved.UnitId, saved.UnitName));
    }

    [Fact]
    public async Task Создание_без_явного_типа_находит_код_классификатора_в_другом_регистре()
    {
        var units = await seed.TypeAsync(CoreRecordTypes.UnitCode, "Единицы");
        var metre = await seed.RecordAsync(units.Id, "м");
        var workType = (await seed.SendAsync(new ProjectModuleTypeCommand(CoreRecordTypes.WorkType with
        {
            Code = CoreRecordTypes.WorkTypeCode.ToLowerInvariant(),
        })))!;
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture,
            CorePermissions.CatalogRead, CorePermissions.WorkTypesEdit);
        using var created = await editor.PostAsJsonAsync("/api/work-types",
            new { displayName = "Монтаж", data = WorkTypeSeed.WorkTypeData("11", "Монтаж", metre) });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        Assert.Equal(workType.Id, (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("compositeTypeId").GetGuid());
    }

    [Theory]
    [InlineData(false, "Шифр")]
    [InlineData(true, "Код")]
    public async Task EstimateQuickCreate_WritesToAnEditableCodeField(bool computedCipher, string expectedKey)
    {
        var units = await seed.TypeAsync(CoreRecordTypes.UnitCode, "Единица измерения");
        var computed = computedCipher ? ",\"computed\":true,\"expression\":\"'SYSTEM'\"" : "";
        var canonical = computedCipher ? """,{"key":"Код","type":"string"}""" : "";
        var type = await seed.TypeAsync(CoreRecordTypes.WorkTypeCode, "Старый классификатор", $$"""
            {"fields":[{"key":"Шифр","type":"string","tags":["identity:1"]{{computed}}},
                {"key":"Наименование","type":"string"},
                {"key":"ЕдиницаИзмерения","type":"complex","typeId":"{{units.Id}}"}{{canonical}}]}
            """);
        var metre = await seed.RecordAsync(units.Id, "м");
        using var estimator = await AccessProbe.SignInAsync(fixture, "Estimator", "wt");
        using var created = await estimator.PostAsJsonAsync("/api/work-types", new
        {
            workType = new { code = "02", name = "Монтаж", unitId = metre.Id, unitName = "м" },
        });
        created.EnsureSuccessStatusCode();
        var body = await created.Content.ReadFromJsonAsync<JsonElement>();
        var fields = body.GetProperty("workTypeFields");
        Assert.Equal(expectedKey, fields.GetProperty("code").GetString());
        Assert.Equal("Наименование", fields.GetProperty("name").GetString());
        var id = body.GetProperty("id").GetGuid();
        var stored = (await seed.SendAsync(new GetCommonDataEntryQuery(id)))!;
        Assert.Equal(type.Id, stored.CompositeTypeId);
        var data = stored.Data.RootElement;
        Assert.Equal("02", data.GetProperty(expectedKey).GetString());
        Assert.Equal("Монтаж", data.GetProperty("Наименование").GetString());
        Assert.False(data.TryGetProperty(computedCipher ? "Шифр" : "Код", out _));
    }

    [Fact]
    public async Task EstimateQuickCreate_KeepsStoredUnitAfterSchemaEdit()
    {
        var (units, root) = await seed.ClassifierAsync(previousSchema: true);
        var type = await seed.TypeAsync("СтарыйПодтип", "Старый подтип", parentId: root.Id);
        var metre = await seed.RecordAsync(units.Id, "м");
        var piece = await seed.RecordAsync(units.Id, "шт");
        var old = await seed.RecordAsync(type.Id, "Монтаж", WorkTypeSeed.WorkTypeData("01", "Монтаж", metre));
        using var estimator = await AccessProbe.SignInAsync(fixture, "Estimator", "wt");
        using var admin = await AccessProbe.SignInAsync(fixture, "Admin", "schema");
        var before = Assert.Single((await estimator.GetFromJsonAsync<JsonElement>("/api/work-types?purpose=choice&q=01"))
            .EnumerateArray());
        Assert.Equal("ЕдиницаИзмерения", before.GetProperty("workTypeFields").GetProperty("unit").GetString());
        using var updated = await admin.PutAsJsonAsync($"/api/document-types/{type.Id}/schema", new
        {
            schema = $$"""
                {"fields":[{"key":"Ед","type":"complex","typeId":"{{units.Id}}","origin":"module","referenceOnly":true}]}
                """,
        });
        updated.EnsureSuccessStatusCode();

        var after = Assert.Single((await estimator.GetFromJsonAsync<JsonElement>("/api/work-types?purpose=choice&q=01"))
            .EnumerateArray());
        Assert.Equal("ЕдиницаИзмерения", after.GetProperty("workTypeFields").GetProperty("unit").GetString());
        using var scope = fixture.Services.CreateScope();
        var port = scope.ServiceProvider.GetRequiredService<IModuleWorkTypes>();
        Assert.Equal(metre.Id, Assert.Single((await port.GetAsync([old.Id]))!).UnitId);

        using var created = await estimator.PostAsJsonAsync("/api/work-types", new
        {
            compositeTypeId = type.Id,
            workType = new { code = "02", name = "Демонтаж", unitId = piece.Id, unitName = "шт" },
        });
        created.EnsureSuccessStatusCode();
        var body = await created.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Ед", body.GetProperty("workTypeFields").GetProperty("unit").GetString());
        Assert.Equal(piece.Id, body.GetProperty("data").GetProperty("Ед").GetProperty("entryId").GetGuid());
        Assert.False(body.GetProperty("data").TryGetProperty("ЕдиницаИзмерения", out _));
        Assert.Equal(piece.Id, Assert.Single((await port.GetAsync([body.GetProperty("id").GetGuid()]))!).UnitId);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task EstimateQuickCreate_KeepsUnitWrittenBeforeAddingSecondProjectedField(bool insertBefore, bool fillAuxiliary)
    {
        var units = await seed.TypeAsync(CoreRecordTypes.UnitCode, "Единица измерения");
        var identity = """
            {"key":"Код","type":"string","tags":["identity:1"]},{"key":"Наименование","type":"string","tags":["identity:2"]}
            """;
        string ProjectedUnit(string key) => $$"""
            {"key":"{{key}}","type":"complex","typeId":"{{units.Id}}","origin":"module","referenceOnly":true}
            """;
        var first = ProjectedUnit("Ед");
        var auxiliary = $$"""{"key":"ЕдиницаТары","type":"complex","typeId":"{{units.Id}}"}""";
        var type = await seed.TypeAsync(CoreRecordTypes.WorkTypeCode, "Старый вид",
            $$"""{"fields":[{{identity}},{{first}},{{auxiliary}}]}""");
        var metre = await seed.RecordAsync(units.Id, "м");
        var piece = await seed.RecordAsync(units.Id, "шт");
        using var estimator = await AccessProbe.SignInAsync(fixture, "Estimator", "wt");
        var request = new { workType = new { code = "01", name = "Монтаж", unitId = metre.Id, unitName = "м" } };
        using var created = await estimator.PostAsJsonAsync("/api/work-types", request);
        created.EnsureSuccessStatusCode();
        var body = await created.Content.ReadFromJsonAsync<JsonElement>();
        var id = body.GetProperty("id").GetGuid();
        Assert.Equal(metre.Id, body.GetProperty("data").GetProperty("Ед").GetProperty("entryId").GetGuid());
        Assert.Equal("Ед", body.GetProperty("workTypeFields").GetProperty("unit").GetString());

        if (fillAuxiliary)
        {
            var data = body.GetProperty("data").Deserialize<Dictionary<string, JsonElement>>()!;
            data["ЕдиницаТары"] = JsonSerializer.SerializeToElement(WorkTypeSeed.Ref(piece));
            using var edit = new HttpRequestMessage(HttpMethod.Put, $"/api/work-types/{id}")
            {
                Content = JsonContent.Create(new { displayName = "01 Монтаж", data = JsonSerializer.Serialize(data) }),
            };
            edit.Headers.TryAddWithoutValidation("If-Match", body.GetProperty("version").GetString());
            using var saved = await estimator.SendAsync(edit);
            saved.EnsureSuccessStatusCode();
        }

        var second = ProjectedUnit("Ед2");
        var fields = insertBefore ? $"{second},{first}" : $"{first},{second}";
        using var admin = await AccessProbe.SignInAsync(fixture, "Admin", "schema");
        using var updated = await admin.PutAsJsonAsync($"/api/document-types/{type.Id}/schema", new
        {
            schema = $$"""{"fields":[{{identity}},{{fields}},{{auxiliary}}]}""",
        });
        updated.EnsureSuccessStatusCode();

        var list = await estimator.GetFromJsonAsync<JsonElement>("/api/work-types?purpose=choice");
        var choice = Assert.Single(list.EnumerateArray());
        Assert.Equal(id, choice.GetProperty("id").GetGuid());
        Assert.Equal("Ед", choice.GetProperty("workTypeFields").GetProperty("unit").GetString());
        var stored = choice.GetProperty("data");
        Assert.Equal(metre.Id, stored.GetProperty("Ед").GetProperty("entryId").GetGuid());
        Assert.False(stored.TryGetProperty("Ед2", out _));
        if (fillAuxiliary)
            Assert.Equal(piece.Id, stored.GetProperty("ЕдиницаТары").GetProperty("entryId").GetGuid());
        using var scope = fixture.Services.CreateScope();
        var port = scope.ServiceProvider.GetRequiredService<IModuleWorkTypes>();
        var read = Assert.Single((await port.GetAsync([id]))!);
        Assert.Equal(((Guid?)metre.Id, "м"), (read.UnitId, read.UnitName));

        using var ambiguous = await estimator.PostAsJsonAsync("/api/work-types", request);
        Assert.Equal(HttpStatusCode.Conflict, ambiguous.StatusCode);
    }

    [Theory]
    [InlineData("ЕдиницаИзмерения", false, true, false)]
    [InlineData("ЕдиницаУчёта", true, true, false)]
    [InlineData("ЕдиницаУчёта", true, false, false)]
    [InlineData("ЕдиницаИзмерения", false, true, true)]
    public async Task DeferredWorkType_KeepsStoredUnitWhenProjectionDoesNotSupplyOne(
        string storedKey, bool twoProjectedFields, bool hasCanonicalField, bool hasEmptyId)
    {
        var units = await seed.TypeAsync(CoreRecordTypes.UnitCode, "Единица измерения");
        var canonical = hasCanonicalField
            ? $$""",{"key":"ЕдиницаИзмерения","type":"complex","typeId":"{{units.Id}}"}"""
            : "";
        var fields = $$"""
            {"key":"Код","type":"string","tags":["identity:1"]},{"key":"Наименование","type":"string","tags":["identity:2"]},
            {"key":"ЕдиницаУчёта","type":"complex","typeId":"{{units.Id}}"}{{canonical}}
            """;
        var type = await seed.TypeAsync(CoreRecordTypes.WorkTypeCode, "Старый вид", $$"""{"fields":[{{fields}}]}""");
        var metre = await seed.RecordAsync(units.Id, "м");
        var data = new Dictionary<string, object>
        {
            ["Код"] = "01", ["Наименование"] = "Монтаж", [storedKey] = WorkTypeSeed.Ref(metre),
        };
        if (hasEmptyId)
            data["Ед"] = new Dictionary<string, object> { ["$ref"] = "catalog", ["entryId"] = Guid.Empty };
        var old = await seed.RecordAsync(type.Id, "Монтаж", JsonSerializer.Serialize(data));
        using var admin = await AccessProbe.SignInAsync(fixture, "Admin", "schema");
        var extra = twoProjectedFields
            ? $$""",{"key":"Ед2","type":"complex","typeId":"{{units.Id}}","origin":"module","referenceOnly":true}"""
            : "";
        using var updated = await admin.PutAsJsonAsync($"/api/document-types/{type.Id}/schema", new
        {
            schema = $$"""
                {"fields":[{{fields}},{"key":"Ед","type":"complex","typeId":"{{units.Id}}",
                    "origin":"module","referenceOnly":true}{{extra}}]}
                """,
        });
        updated.EnsureSuccessStatusCode();

        using var estimator = await AccessProbe.SignInAsync(fixture, "Estimator", "wt");
        var choice = Assert.Single((await estimator.GetFromJsonAsync<JsonElement>("/api/work-types?purpose=choice"))
            .EnumerateArray());
        Assert.Equal(storedKey, choice.GetProperty("workTypeFields").GetProperty("unit").GetString());
        using var scope = fixture.Services.CreateScope();
        var port = scope.ServiceProvider.GetRequiredService<IModuleWorkTypes>();
        var read = Assert.Single((await port.GetAsync([old.Id]))!);
        Assert.Equal(((Guid?)metre.Id, "м"), (read.UnitId, read.UnitName));
    }

    [Theory]
    [InlineData("17")]
    [InlineData("9007199254740993")]
    public async Task DeferredWorkType_PreservesNumericCipherText(string cipher)
    {
        var units = await seed.TypeAsync(CoreRecordTypes.UnitCode, "Единица измерения");
        var type = await seed.TypeAsync(CoreRecordTypes.WorkTypeCode, "Старый вид", $$"""
            {"fields":[{"key":"Шифр","type":"string","tags":["identity:1"]},{"key":"Код","type":"string"},
                {"key":"Наименование","type":"string"},{"key":"ЕдиницаИзмерения","type":"complex","typeId":"{{units.Id}}"}]}
            """);
        var old = await seed.RecordAsync(type.Id, "Монтаж", $$"""{"Шифр":{{cipher}},"Код":"{{cipher}}","Наименование":"Монтаж"}""");
        using var estimator = await AccessProbe.SignInAsync(fixture, "Estimator", "wt");
        var choice = Assert.Single((await estimator.GetFromJsonAsync<JsonElement>($"/api/work-types?purpose=choice&q={cipher}"))
            .EnumerateArray());
        var catalog = await estimator.GetFromJsonAsync<JsonElement>("/api/common-data/system-catalog");
        var catalogEntry = Assert.Single(catalog.GetProperty("entries").EnumerateArray(),
            entry => entry.GetProperty("id").GetGuid() == old.Id);
        foreach (var answer in new[] { choice, catalogEntry })
        {
            var keys = answer.GetProperty("workTypeFields");
            Assert.Equal("Шифр", keys.GetProperty("code").GetString());
            Assert.Equal(cipher, keys.GetProperty("codeText").GetString());
            Assert.Equal(cipher, answer.GetProperty("data").GetProperty("Шифр").GetRawText());
        }
    }

    [Fact]
    public async Task DeferredWorkType_ReadsCodeSavedByTheOldEstimateForm()
    {
        var units = await seed.TypeAsync(CoreRecordTypes.UnitCode, "Единица измерения");
        var type = await seed.TypeAsync(CoreRecordTypes.WorkTypeCode, "Старый классификатор", $$"""
            {"fields":[{"key":"Шифр","type":"string","tags":["identity:1"]},
                {"key":"Наименование","type":"string"},
                {"key":"ЕдиницаИзмерения","type":"complex","typeId":"{{units.Id}}"}]}
            """);
        var metre = await seed.RecordAsync(units.Id, "м");
        using var estimator = await AccessProbe.SignInAsync(fixture, "Estimator", "wt");
        using var created = await estimator.PostAsJsonAsync("/api/work-types", new
        {
            compositeTypeId = type.Id,
            displayName = "Монтаж",
            data = WorkTypeSeed.WorkTypeData("PRJ-717", "Монтаж", metre),
        });
        created.EnsureSuccessStatusCode();
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var choice = Assert.Single((await estimator.GetFromJsonAsync<JsonElement>("/api/work-types?purpose=choice&q=PRJ-717"))
            .EnumerateArray());
        var catalog = await estimator.GetFromJsonAsync<JsonElement>("/api/common-data/system-catalog");
        var catalogEntry = Assert.Single(catalog.GetProperty("entries").EnumerateArray(),
            entry => entry.GetProperty("id").GetGuid() == id);
        foreach (var answer in new[] { choice, catalogEntry })
        {
            Assert.Equal(id, answer.GetProperty("id").GetGuid());
            var key = answer.GetProperty("workTypeFields").GetProperty("code").GetString();
            Assert.Equal("Код", key);
            Assert.Equal("PRJ-717", answer.GetProperty("data").GetProperty(key!).GetString());
        }
        using var scope = fixture.Services.CreateScope();
        var port = scope.ServiceProvider.GetRequiredService<IModuleWorkTypes>();
        Assert.Equal("PRJ-717", Assert.Single((await port.GetAsync([id]))!).Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EstimateQuickCreate_UsesProjectedLegacyFieldsInBothEndpointsAndModulePort(bool useSubtype)
    {
        var units = await ProjectEstimateUnitsAsync();
        var type = await seed.TypeAsync(CoreRecordTypes.WorkTypeCode, "Старый классификатор", $$"""
            {"fields":[{"key":"Шифр","type":"string","tags":["identity:1"]},
                {"key":"Работа","type":"string","tags":["identity:2"]},
                {"key":"ЕдиницаИзмерения","type":"complex","typeId":"{{units.Id}}"},
                {"key":"Ед","type":"complex","typeId":"{{units.Id}}","origin":"module","referenceOnly":true}]}
            """);
        var child = useSubtype ? await seed.TypeAsync("СпециальныеРаботы", "Специальные работы", parentId: type.Id) : null;
        var okei = await seed.TypeAsync("ОКЕИ", "ОКЕИ", parentId: units.Id);
        var metre = await seed.RecordAsync(okei.Id, "м");
        await CheckEstimateProjectionAsync(type, refusal: null);
        using var estimator = await AccessProbe.SignInAsync(fixture, "Estimator", "wt");
        using var created = await estimator.PostAsJsonAsync("/api/work-types", new
        {
            compositeTypeId = child?.Id,
            displayName = "03 Прокладка кабеля",
            workType = new { code = "03", name = "Прокладка кабеля", unitId = metre.Id, unitName = "м" },
        });
        created.EnsureSuccessStatusCode();
        var body = await created.Content.ReadFromJsonAsync<JsonElement>();
        var id = body.GetProperty("id").GetGuid();
        Assert.Equal(child?.Id ?? type.Id, body.GetProperty("compositeTypeId").GetGuid());
        var choice = Assert.Single((await estimator.GetFromJsonAsync<JsonElement>("/api/work-types?purpose=choice&q=03")).EnumerateArray());
        var systemCatalog = await estimator.GetFromJsonAsync<JsonElement>("/api/common-data/system-catalog");
        var systemChoice = Assert.Single(systemCatalog.GetProperty("entries").EnumerateArray(),
            entry => entry.GetProperty("id").GetGuid() == id);
        foreach (var answer in new[] { body, choice, systemChoice })
        {
            Assert.Equal("Шифр", answer.GetProperty("workTypeFields").GetProperty("code").GetString());
            Assert.Equal("Ед", answer.GetProperty("workTypeFields").GetProperty("unit").GetString());
            Assert.Equal(metre.Id, answer.GetProperty("data").GetProperty("Ед").GetProperty("entryId").GetGuid());
            Assert.False(answer.GetProperty("data").TryGetProperty("Код", out _));
        }
        using var scope = fixture.Services.CreateScope();
        var port = scope.ServiceProvider.GetRequiredService<IModuleWorkTypes>();
        var read = Assert.Single((await port.GetAsync([id]))!);
        Assert.Equal(("03", "Прокладка кабеля", (Guid?)metre.Id, "м"), (read.Code, read.Name, read.UnitId, read.UnitName));
    }

    [Theory]
    [InlineData(false, "complex")]
    [InlineData(true, "complex")]
    [InlineData(false, "doc-ref")]
    [InlineData(true, "doc-ref")]
    public async Task EstimateQuickCreate_UsesCanonicalFieldsWhileProjectionIsDeferred(bool hasSingleIdentity, string unitKind)
    {
        var units = await ProjectEstimateUnitsAsync();
        var nameTags = hasSingleIdentity ? ""","tags":["identity"]""" : "";
        var type = await seed.TypeAsync(CoreRecordTypes.WorkTypeCode, "Старый классификатор", $$"""
            {"fields":[{"key":"Код","type":"string"},{"key":"Наименование","type":"string"{{nameTags}}},
                {"key":"ЕдиницаИзмерения","type":"{{unitKind}}","typeId":"{{units.Id}}","required":true}]}
            """);
        await seed.RecordAsync(type.Id, "Старая карточка", """{"Код":"00","Наименование":"Старая карточка"}""");
        var metre = await seed.RecordAsync(units.Id, "м");
        var refusal = hasSingleIdentity ? "один компонент" : unitKind == "doc-ref"
            ? "несовместимый вид или цель ссылки" : "карточек без допустимой ссылки";
        await CheckEstimateProjectionAsync(type, refusal);
        using var estimator = await AccessProbe.SignInAsync(fixture, "Estimator", "wt");
        using var created = await estimator.PostAsJsonAsync("/api/work-types", new
        {
            displayName = "03 Прокладка кабеля",
            workType = new { code = "03", name = "Прокладка кабеля", unitId = metre.Id, unitName = "м" },
        });
        created.EnsureSuccessStatusCode();
        var body = await created.Content.ReadFromJsonAsync<JsonElement>();
        var choices = await estimator.GetFromJsonAsync<JsonElement>("/api/work-types?purpose=choice&q=03");
        foreach (var answer in new[] { body, Assert.Single(choices.EnumerateArray()) })
        {
            Assert.Equal(type.Id, answer.GetProperty("compositeTypeId").GetGuid());
            Assert.Equal("Код", answer.GetProperty("workTypeFields").GetProperty("code").GetString());
            Assert.Equal("Наименование", answer.GetProperty("workTypeFields").GetProperty("name").GetString());
            Assert.Equal("ЕдиницаИзмерения", answer.GetProperty("workTypeFields").GetProperty("unit").GetString());
            Assert.Equal("03", answer.GetProperty("data").GetProperty("Код").GetString());
            Assert.Equal(metre.Id, answer.GetProperty("data").GetProperty("ЕдиницаИзмерения").GetProperty("entryId").GetGuid());
        }
        using var scope = fixture.Services.CreateScope();
        var port = scope.ServiceProvider.GetRequiredService<IModuleWorkTypes>();
        Assert.Equal(metre.Id, Assert.Single((await port.GetAsync([body.GetProperty("id").GetGuid()]))!).UnitId);
    }

    [Theory]
    [InlineData("ЕдиницаИзмерения", true, false, false, "complex")]
    [InlineData("ЕдиницаИзмерения", true, true, false, "complex")]
    [InlineData("ЕдиницаИзмерения", true, true, true, "complex")]
    [InlineData("ЕдиницаИзмерения", true, true, true, "doc-ref")]
    [InlineData("ОсновнаяЕдиница", false, false, false, "complex")]
    [InlineData("ОсновнаяЕдиница", false, true, true, "complex")]
    [InlineData("ОсновнаяЕдиница", false, true, true, "doc-ref")]
    public async Task DeferredWorkType_ReadsStoredUnitAndKeepsTheCanonicalFieldForQuickWrite(
        string actualUnit, bool canonical, bool hasLegacy, bool hasBoth, string legacyKind)
    {
        var units = await ProjectEstimateUnitsAsync();
        var type = await seed.TypeAsync(CoreRecordTypes.WorkTypeCode, "Старый классификатор", $$"""
            {"fields":[{"key":"Код","type":"string","tags":["identity:1"]},{"key":"Наименование","type":"string","tags":["identity:2"]},
              {"key":"ЕдиницаУчёта","type":"{{legacyKind}}","typeId":"{{units.Id}}"},
              {"key":"{{actualUnit}}","type":"complex","typeId":"{{units.Id}}","required":true}]}
            """);
        var metre = await seed.RecordAsync(units.Id, "м");
        var storedKey = hasLegacy ? "ЕдиницаУчёта" : actualUnit;
        var fields = new Dictionary<string, object>
        {
            ["Код"] = "01", ["Наименование"] = "Трасса", [storedKey] = WorkTypeSeed.Ref(metre),
        };
        if (hasBoth) fields[actualUnit] = WorkTypeSeed.Ref(await seed.RecordAsync(units.Id, "шт"));
        var old = await seed.RecordAsync(type.Id, "Трасса", JsonSerializer.Serialize(fields));
        var known = canonical || hasLegacy;
        var catalog = await CheckEstimateProjectionAsync(type, "несколько полей");

        using var estimator = await AccessProbe.SignInAsync(fixture, "Estimator", "wt");
        var choice = Assert.Single((await estimator.GetFromJsonAsync<JsonElement>("/api/work-types?purpose=choice&q=01")).EnumerateArray());
        Assert.Equal(old.Id, choice.GetProperty("id").GetGuid());
        var choiceFields = choice.GetProperty("workTypeFields");
        var choiceUnit = choiceFields.TryGetProperty("unit", out var unit) ? unit.GetString() : null;
        Assert.Equal(known ? storedKey : null, choiceUnit);
        using var scope = fixture.Services.CreateScope();
        var port = scope.ServiceProvider.GetRequiredService<IModuleWorkTypes>();
        Assert.Equal(known ? (Guid?)metre.Id : null, Assert.Single((await port.GetAsync([old.Id]))!).UnitId);
        Assert.Equal(new CoreCatalogUnitValue(known ? "reference" : "unknown", 1, 0), Assert.Single(catalog.Units));
        using var created = await estimator.PostAsJsonAsync("/api/work-types", new
        {
            workType = new { code = "02", name = "Прокладка кабеля", unitId = metre.Id, unitName = "м" },
        });
        var canWrite = canonical || legacyKind == "doc-ref";
        Assert.Equal(canWrite ? HttpStatusCode.OK : HttpStatusCode.Conflict, created.StatusCode);
        if (!canWrite) return;
        var body = await created.Content.ReadFromJsonAsync<JsonElement>();
        var data = body.GetProperty("data");
        Assert.False(data.TryGetProperty("ЕдиницаУчёта", out _));
        Assert.Equal(metre.Id, data.GetProperty(actualUnit).GetProperty("entryId").GetGuid());
        Assert.Equal(metre.Id, Assert.Single((await port.GetAsync([body.GetProperty("id").GetGuid()]))!).UnitId);
    }

    [Theory]
    [InlineData("identity")]
    [InlineData("identity:1")]
    public async Task DeferredWorkType_KeepsTaggedCipherForEstimateAndModuleLookup(string codeTag)
    {
        var units = await ProjectEstimateUnitsAsync();
        var type = await seed.TypeAsync(CoreRecordTypes.WorkTypeCode, "Старый классификатор", $$"""
            {"fields":[{"key":"Шифр","type":"string","tags":["{{codeTag}}"]},
                {"key":"Код","type":"string"},{"key":"Наименование","type":"string"},
                {"key":"Ед","type":"complex","typeId":"{{units.Id}}"}]}
            """);
        var old = await seed.RecordAsync(type.Id, "Монтаж", """
            {"Шифр":"PRJ-717","Код":"INTERNAL-019","Наименование":"Монтаж"}
            """);
        await CheckEstimateProjectionAsync(type, "один компонент");
        using var estimator = await AccessProbe.SignInAsync(fixture, "Estimator", "wt");
        var choice = Assert.Single((await estimator.GetFromJsonAsync<JsonElement>("/api/work-types?purpose=choice&q=PRJ-717"))
            .EnumerateArray());
        Assert.Equal(old.Id, choice.GetProperty("id").GetGuid());
        Assert.Equal("Шифр", choice.GetProperty("workTypeFields").GetProperty("code").GetString());
        Assert.Equal("Наименование", choice.GetProperty("workTypeFields").GetProperty("name").GetString());
        using var scope = fixture.Services.CreateScope();
        var port = scope.ServiceProvider.GetRequiredService<IModuleWorkTypes>();
        Assert.Equal("PRJ-717", Assert.Single((await port.GetAsync([old.Id]))!).Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeferredWorkType_UsesSecondIdentityComponentAsName(bool hasAuxiliaryName)
    {
        var units = await ProjectEstimateUnitsAsync();
        var auxiliary = hasAuxiliaryName ? """,{"key":"Наименование","type":"string"}""" : "";
        var type = await seed.TypeAsync(CoreRecordTypes.WorkTypeCode, "Старый классификатор", $$"""
            {"fields":[{"key":"Код","type":"string"},{"key":"Работа","type":"string","tags":["identity:2"]},
                {"key":"Ед","type":"complex","typeId":"{{units.Id}}"}{{auxiliary}}]}
            """);
        var old = await seed.RecordAsync(type.Id, "Монтаж", """{"Код":"PRJ-717","Работа":"Монтаж"}""");
        var metre = await seed.RecordAsync(units.Id, "м");
        await CheckEstimateProjectionAsync(type, "один компонент");
        using var estimator = await AccessProbe.SignInAsync(fixture, "Estimator", "wt");
        var choice = Assert.Single((await estimator.GetFromJsonAsync<JsonElement>("/api/work-types?purpose=choice&q=PRJ-717"))
            .EnumerateArray());
        Assert.Equal(old.Id, choice.GetProperty("id").GetGuid());

        using var created = await estimator.PostAsJsonAsync("/api/work-types", new
        {
            displayName = "R-17 Монтаж щита",
            workType = new { code = "R-17", name = "Монтаж щита", unitId = metre.Id, unitName = "м" },
        });
        created.EnsureSuccessStatusCode();
        var body = await created.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Код", body.GetProperty("workTypeFields").GetProperty("code").GetString());
        Assert.Equal("Работа", body.GetProperty("workTypeFields").GetProperty("name").GetString());
        var data = body.GetProperty("data");
        Assert.Equal("R-17", data.GetProperty("Код").GetString());
        Assert.Equal("Монтаж щита", data.GetProperty("Работа").GetString());
        Assert.False(data.TryGetProperty("Наименование", out _));
        using var scope = fixture.Services.CreateScope();
        var port = scope.ServiceProvider.GetRequiredService<IModuleWorkTypes>();
        var work = Assert.Single((await port.GetAsync([body.GetProperty("id").GetGuid()]))!);
        Assert.Equal(("R-17", "Монтаж щита"), (work.Code, work.Name));
    }
}
