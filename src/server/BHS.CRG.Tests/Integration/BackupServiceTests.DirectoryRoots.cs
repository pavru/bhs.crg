using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Api.Modules;
using BHS.CRG.Application.Backup;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Schema;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Modules.Ports;
using BHS.CRG.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public partial class BackupServiceTests
{
    [Fact]
    public async Task AmbiguousRoots_ReportTheRefusalAndKeepSavedDefinitions()
    {
        var seed = new WorkTypeSeed(fixture);
        var person = await seed.TypeAsync(CoreRecordTypes.PersonCode, "Персона");
        foreach (var code in new[] { CoreRecordTypes.WorkTypeCode, CoreRecordTypes.WorkVariantCode, CoreRecordTypes.EmployeeCode })
        {
            var parent = code == CoreRecordTypes.EmployeeCode ? person.Id : (Guid?)null;
            await seed.TypeAsync(code.ToLowerInvariant(), $"{code} — строчные", parentId: parent);
            await seed.TypeAsync(code.ToUpperInvariant(), $"{code} — заглавные", parentId: parent);
        }
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.CatalogRead,
            CorePermissions.EmployeesRead, CorePermissions.EmployeesEdit, CorePermissions.WorkTypesEdit);
        foreach (var path in new[] { "/api/work-types", "/api/work-variants", "/api/employees" })
        {
            using var response = await editor.PostAsJsonAsync(path, new { displayName = "Лишняя запись", data = "{}" });
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Equal("ambiguous-root", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("reason").GetString());
        }
        var access = await editor.GetFromJsonAsync<JsonElement>("/api/account/access");
        Assert.Equal("directory-missing", access.GetProperty("employeeReason").GetString());
        Assert.Null(await seed.SendAsync(new ProjectModuleTypeCommand(CoreRecordTypes.WorkType)));
        Assert.Null(await seed.SendAsync(new ProjectModuleTypeCommand(CoreRecordTypes.WorkVariant)));
        Assert.Null(await seed.SendAsync(new ProjectModuleTypeCommand(CoreRecordTypes.Employee)));
        var inventory = Assert.Single(await seed.SendAsync(new CoreCatalogInventoryQuery()),
            item => item.Catalog == CoreRecordTypes.WorkTypeCode);
        Assert.Null(inventory.RootId);
        Assert.Contains("однозначного корня", inventory.Reason);
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Empty(await db.DomainObjects.ToListAsync());
        var codes = await db.DocumentTypes.Select(type => type.Code).ToListAsync();
        Assert.DoesNotContain(CoreRecordTypes.WorkTypeCode, codes);
        Assert.DoesNotContain(CoreRecordTypes.WorkVariantCode, codes);
        Assert.DoesNotContain(CoreRecordTypes.EmployeeCode, codes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestoredUnitRoots_KeepSavedReferencesAndTheQuickFormTarget(bool exactFirst)
    {
        var unitsCode = CoreRecordTypes.UnitCode;
        var earlier = LegacyType(exactFirst ? unitsCode : unitsCode.ToLowerInvariant(), """{"fields":[]}""")
            with { Name = "Ранний справочник" };
        var later = LegacyType(exactFirst ? unitsCode.ToLowerInvariant() : unitsCode, """{"fields":[]}""")
            with { Name = "Справочник из копии" };
        var now = DateTimeOffset.UtcNow;
        var metre = new BackupCommonDataEntry(Guid.NewGuid(), "м", earlier.Id, JsonSerializer.SerializeToElement(new { }),
            "System", null, now, now);
        var piece = metre with { Id = Guid.NewGuid(), DisplayName = "шт", CompositeTypeId = later.Id };
        await ImportManifestZipAsync(ManifestWith([earlier]) with { CommonDataEntries = [metre] });

        var seed = new WorkTypeSeed(fixture);
        var classifier = Assert.IsType<BHS.CRG.Domain.Documents.DocumentType>(
            await seed.SendAsync(new ProjectModuleTypeCommand(CoreRecordTypes.WorkType)));
        var site = await seed.SendAsync(new CreateConstructionCommand("Два справочника", Guid.NewGuid()));
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture,
            CorePermissions.TypesRead, CorePermissions.CatalogRead, CorePermissions.WorkTypesEdit);
        using var first = await QuickAsync(editor, "01", metre.Id, classifier.Id, earlier.Id);
        first.EnsureSuccessStatusCode();
        var firstId = (await first.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var planKey = new PlanItemKey(firstId, site.Id, null, metre.Id);
        using (var scope = fixture.Services.CreateScope())
            Assert.True((await scope.ServiceProvider.GetRequiredService<IModulePlanItems>()
                .FindOrCreateAsync(planKey)).Item!.Created);

        var copy = ManifestWith([later]) with { CommonDataEntries = [piece] };
        await ImportManifestZipAsync(copy);
        await ImportManifestZipAsync(copy);
        // Тот же проектор, который отрабатывает при запуске сервера после восстановления.
        using (var scope = fixture.Services.CreateScope())
            await scope.ServiceProvider.ProjectModuleTypesAsync();

        using var readScope = fixture.Services.CreateScope();
        var services = readScope.ServiceProvider;
        var db = services.GetRequiredService<AppDbContext>();
        var all = await db.DocumentTypes.AsNoTracking().ToListAsync();
        var effective = DocumentTypeSchemaReader.EffectiveFields(classifier.Id, all.ToDictionary(type => type.Id));
        Assert.Equal(earlier.Id, Assert.Single(effective, field => field.Key == unitsCode).TypeId);
        var inventory = Assert.Single(await seed.SendAsync(new CoreCatalogInventoryQuery()), item => item.Catalog == unitsCode);
        Assert.Equal(exactFirst ? earlier.Id : later.Id, inventory.RootId);
        var unitPort = services.GetRequiredService<IModuleUnits>();
        Assert.Equal(2, (await unitPort.GetAsync([metre.Id, piece.Id]))!.Count);
        Assert.Equal(exactFirst ? metre.Id : piece.Id, Assert.Single((await unitPort.SearchAsync(null, 20))!.Items).Id);
        var workPort = services.GetRequiredService<IModuleWorkTypes>();
        var saved = Assert.Single((await workPort.GetAsync([firstId]))!);
        Assert.Equal(((Guid?)metre.Id, "м"), (saved.UnitId, saved.UnitName));
        var planPort = services.GetRequiredService<IModulePlanItems>();
        Assert.False((await planPort.FindOrCreateAsync(planKey)).Item!.Created);
        Assert.True((await planPort.FindOrCreateAsync(planKey with { UnitId = piece.Id })).Item!.Created);

        var type = await editor.GetFromJsonAsync<JsonElement>($"/api/document-types/{classifier.Id}");
        Assert.Equal(earlier.Id, type.GetProperty("workTypeUnitTypeId").GetGuid());
        Assert.Equal(earlier.Id, Assert.Single(type.GetProperty("workTypeUnitChoiceTypeIds").EnumerateArray()).GetGuid());
        using var wrong = await QuickAsync(editor, "02", piece.Id, classifier.Id, earlier.Id);
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        using var stale = await QuickAsync(editor, "02", metre.Id, classifier.Id, later.Id);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using var second = await QuickAsync(editor, "02", metre.Id, classifier.Id, earlier.Id);
        second.EnsureSuccessStatusCode();
        var response = await second.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(metre.Id, response.GetProperty("data").GetProperty(unitsCode).GetProperty("entryId").GetGuid());
        await seed.ArchiveAsync(metre.Id);
        using var archived = await QuickAsync(editor, "03", metre.Id, classifier.Id, earlier.Id);
        Assert.Equal(HttpStatusCode.BadRequest, archived.StatusCode);
    }

    private static Task<HttpResponseMessage> QuickAsync(HttpClient client, string code, Guid unit, Guid classifier, Guid target) =>
        client.PostAsJsonAsync("/api/work-types", new
        {
            displayName = $"Вид {code}",
            workType = new { code, name = $"Вид {code}", unitId = unit, unitName = "м", workTypeId = classifier, unitTypeId = target },
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProjectionWithAnUnavailableSavedUnitTargetLeavesTheCurrentSchema(bool exists)
    {
        var seed = new WorkTypeSeed(fixture);
        await seed.TypeAsync(CoreRecordTypes.UnitCode, "Системные единицы");
        var oldTarget = exists ? (await seed.TypeAsync("Тара", "Тара")).Id : Guid.NewGuid();
        var work = await seed.TypeAsync(CoreRecordTypes.WorkTypeCode, "Прежний вид работы",
            $$"""{"fields":[{"key":"ЕдиницаИзмерения","type":"complex","typeId":"{{oldTarget}}"}]}""");

        Assert.Null(await seed.SendAsync(new ProjectModuleTypeCommand(CoreRecordTypes.WorkType)));
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var types = await db.DocumentTypes.AsNoTracking().ToListAsync();
        var reason = ModuleTypeProjectionHandler.MissingTargetOf(CoreRecordTypes.WorkType, types);
        Assert.Contains(oldTarget.ToString(), reason);
        var fields = DocumentTypeSchemaReader.OwnFields(Assert.Single(types, type => type.Id == work.Id).Schema);
        Assert.Equal(oldTarget, Assert.Single(fields).TypeId);
    }

    [Fact]
    public async Task RestoredEmployeeRoot_LeavesThePreviousCardsBehindTheirOwnDoor()
    {
        var seed = new WorkTypeSeed(fixture);
        var person = await seed.TypeAsync(CoreRecordTypes.PersonCode, "Персона");
        var legacy = await seed.TypeAsync("сОтРуДнИк", "Прежние сотрудники", parentId: person.Id);
        var subtype = await seed.TypeAsync("Монтажник", "Монтажник", parentId: legacy.Id);
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesRead,
            CorePermissions.CatalogRead, CorePermissions.EmployeesRead, CorePermissions.EmployeesEdit);
        using var general = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.CatalogRead,
            CorePermissions.EmployeesRead, CorePermissions.CatalogEdit);
        var access = await general.GetFromJsonAsync<JsonElement>("/api/account/access");
        Assert.Equal("not-linked", access.GetProperty("employeeReason").GetString());
        using var setup = await editor.PostAsync("/api/employees/directory", null);
        setup.EnsureSuccessStatusCode();
        var existing = await setup.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(existing.GetProperty("created").GetBoolean());
        Assert.Equal(legacy.Id, existing.GetProperty("typeId").GetGuid());

        using var made = await editor.PostAsJsonAsync("/api/employees",
            new { compositeTypeId = subtype.Id, displayName = "Монтажник", data = "{}" });
        made.EnsureSuccessStatusCode();
        var card = await made.Content.ReadFromJsonAsync<JsonElement>();
        var id = card.GetProperty("id").GetGuid();
        var path = $"/api/employees/{id}";
        var common = $"/api/common-data/{id}";
        var before = Assert.Single((await editor.GetFromJsonAsync<JsonElement[]>("/api/employees"))!);
        Assert.Equal(id, before.GetProperty("id").GetGuid());

        var exact = LegacyType(CoreRecordTypes.EmployeeCode, """{"fields":[]}""") with { ParentId = person.Id };
        await ImportManifestZipAsync(ManifestWith([exact]));
        using var newCard = await editor.PostAsJsonAsync("/api/employees", new { displayName = "Новый", data = "{}" });
        newCard.EnsureSuccessStatusCode();
        Assert.Equal(exact.Id, (await newCard.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("compositeTypeId").GetGuid());
        using var scope = fixture.Services.CreateScope();
        Assert.Equal(id, Assert.Single((await scope.ServiceProvider.GetRequiredService<IModuleEmployees>().GetAsync([id]))!).Id);
        var type = await editor.GetFromJsonAsync<JsonElement>($"/api/document-types/{subtype.Id}");
        Assert.Equal(legacy.Id, type.GetProperty("ownDoorRootId").GetGuid());
        Assert.Equal(exact.Id, type.GetProperty("ownDoorPreferredRootId").GetGuid());
        using var read = await editor.GetAsync(path);
        read.EnsureSuccessStatusCode();

        var change = new { displayName = "Монтажник II", data = "{}" };
        general.DefaultRequestHeaders.TryAddWithoutValidation("If-Match", card.GetProperty("version").GetString());
        using var refusedEdit = await general.PutAsJsonAsync(common, change);
        using var refusedDelete = await general.DeleteAsync(common);
        using var refusedArchive = await general.PostAsync(common + "/archive", null);
        foreach (var refusal in new[] { refusedEdit, refusedDelete, refusedArchive })
        {
            Assert.Equal(HttpStatusCode.Conflict, refusal.StatusCode);
            Assert.Equal("/api/employees", (await refusal.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("door").GetString());
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await general.PutAsJsonAsync(path, change)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await editor.PutAsJsonAsync(path, change)).StatusCode);
        editor.DefaultRequestHeaders.TryAddWithoutValidation("If-Match", "1");
        Assert.Equal(HttpStatusCode.Conflict, (await editor.PutAsJsonAsync(path, change)).StatusCode);
        editor.DefaultRequestHeaders.Remove("If-Match");
        editor.DefaultRequestHeaders.TryAddWithoutValidation("If-Match", card.GetProperty("version").GetString());
        using var saved = await editor.PutAsJsonAsync(path, change);
        saved.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task RestoredWorkAndVariantRoots_KeepTheDeclaredWorkTypeAndCheckTwinsAcrossRoots()
    {
        var seed = new WorkTypeSeed(fixture);
        var unitType = await seed.TypeAsync(CoreRecordTypes.UnitCode, "Единицы");
        var metre = await seed.RecordAsync(unitType.Id, "м");
        var formerWork = (await seed.SendAsync(new ProjectModuleTypeCommand(CoreRecordTypes.WorkType with
        {
            Code = CoreRecordTypes.WorkTypeCode.ToLowerInvariant(),
        })))!;
        var formerVariant = (await seed.SendAsync(new ProjectModuleTypeCommand(CoreRecordTypes.WorkVariant with
        {
            Code = CoreRecordTypes.WorkVariantCode.ToLowerInvariant(),
        })))!;
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.CatalogRead, CorePermissions.WorkTypesEdit);
        var formerData = WorkTypeSeed.WorkTypeData("01", "Прежний вид", metre);
        using var createdWork = await editor.PostAsJsonAsync("/api/work-types", new { displayName = "Прежний вид", data = formerData });
        createdWork.EnsureSuccessStatusCode();
        var previous = await createdWork.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(formerWork.Id, previous.GetProperty("compositeTypeId").GetGuid());
        var formerRecord = (await seed.SendAsync(new GetCommonDataEntryQuery(previous.GetProperty("id").GetGuid())))!;
        const string savedNames = "/api/work-types?purpose=display&forSavedReferences=true";
        var before = await editor.GetFromJsonAsync<JsonElement[]>(savedNames);
        Assert.Equal(formerRecord.Id, Assert.Single(before!).GetProperty("id").GetGuid());
        var earlierData = WorkVariantSeed.Data(formerRecord, "В лотке");
        using var createdVariant = await editor.PostAsJsonAsync("/api/work-variants", new { data = earlierData });
        createdVariant.EnsureSuccessStatusCode();
        var previousVariant = await createdVariant.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(formerVariant.Id, previousVariant.GetProperty("compositeTypeId").GetGuid());

        var exactWork = LegacyType(CoreRecordTypes.WorkTypeCode, formerWork.Schema.RootElement.GetRawText());
        var exactVariant = LegacyType(CoreRecordTypes.WorkVariantCode, formerVariant.Schema.RootElement.GetRawText());
        await ImportManifestZipAsync(ManifestWith([exactWork, exactVariant]));
        using var defaultWork = await editor.PostAsJsonAsync("/api/work-types",
            new { displayName = "Точный вид", data = WorkTypeSeed.WorkTypeData("02", "Точный вид", metre) });
        defaultWork.EnsureSuccessStatusCode();
        var chosen = await defaultWork.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(exactWork.Id, chosen.GetProperty("compositeTypeId").GetGuid());
        var names = (await editor.GetFromJsonAsync<JsonElement[]>(savedNames))!
            .ToDictionary(row => row.GetProperty("id").GetGuid(), row => row.GetProperty("displayName").GetString());
        Assert.Equal("Прежний вид", names[formerRecord.Id]);
        Assert.Equal("Точный вид", names[chosen.GetProperty("id").GetGuid()]);
        foreach (var query in new[] { "purpose=display", "purpose=choice&forSavedReferences=true" })
        {
            var offered = await editor.GetFromJsonAsync<JsonElement[]>($"/api/work-types?{query}");
            Assert.Equal(chosen.GetProperty("id").GetGuid(), Assert.Single(offered!).GetProperty("id").GetGuid());
        }
        using var duplicate = await editor.PostAsJsonAsync("/api/work-variants", new { data = earlierData });
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        var exactRecord = (await seed.SendAsync(new GetCommonDataEntryQuery(chosen.GetProperty("id").GetGuid())))!;
        using var invalid = await editor.PostAsJsonAsync("/api/work-variants",
            new { data = WorkVariantSeed.Data(exactRecord, "На стене") });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        using var made = await editor.PostAsJsonAsync("/api/work-variants",
            new { data = WorkVariantSeed.Data(formerRecord, "На стене") });
        made.EnsureSuccessStatusCode();
        var result = await made.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(exactVariant.Id, result.GetProperty("compositeTypeId").GetGuid());
        Assert.Equal(formerRecord.Id, result.GetProperty("workTypeId").GetGuid());

        var madePath = $"/api/work-variants/{result.GetProperty("id").GetGuid()}";
        var previousPath = $"/api/work-variants/{previousVariant.GetProperty("id").GetGuid()}";
        using var moved = await WriteVariantAsync(HttpMethod.Put, madePath, result, new { displayName = "В лотке", data = earlierData });
        Assert.Equal(HttpStatusCode.Conflict, moved.StatusCode);
        using var removed = await WriteVariantAsync(HttpMethod.Post, madePath + "/archive", result);
        removed.EnsureSuccessStatusCode();
        var removedVersion = await removed.Content.ReadFromJsonAsync<JsonElement>();
        var renamedData = WorkVariantSeed.Data(formerRecord, "На стене");
        using var renamed = await WriteVariantAsync(HttpMethod.Put, previousPath, previousVariant,
            new { displayName = "На стене", data = renamedData });
        renamed.EnsureSuccessStatusCode();
        using var restore = await WriteVariantAsync(HttpMethod.Post, madePath + "/unarchive", removedVersion);
        Assert.Equal(HttpStatusCode.Conflict, restore.StatusCode);

        await seed.ArchiveAsync(formerRecord.Id);
        var afterArchive = await editor.GetFromJsonAsync<JsonElement[]>(savedNames);
        var archivedName = Assert.Single(afterArchive!, row => row.GetProperty("id").GetGuid() == formerRecord.Id);
        Assert.Equal("Прежний вид", archivedName.GetProperty("displayName").GetString());
        using var archived = await editor.PostAsJsonAsync("/api/work-variants",
            new { data = WorkVariantSeed.Data(formerRecord, "По полу") });
        Assert.Equal(HttpStatusCode.Conflict, archived.StatusCode);

        async Task<HttpResponseMessage> WriteVariantAsync(HttpMethod method, string path, JsonElement seen, object? body = null)
        {
            using var request = new HttpRequestMessage(method, path);
            request.Headers.TryAddWithoutValidation("If-Match", seen.GetProperty("version").GetString());
            if (body is not null) request.Content = JsonContent.Create(body);
            return await editor.SendAsync(request);
        }
    }
}
