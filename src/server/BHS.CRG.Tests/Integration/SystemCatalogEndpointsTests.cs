using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using BHS.CRG.Api.Auth;
using BHS.CRG.Application.Documents;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Objects;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Modules;
using BHS.CRG.Modules.Costs;
using BHS.CRG.Modules.Ports;
using BHS.CRG.Tests.Support;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

[Collection("Integration")]
public sealed class SystemCatalogEndpointsTests(IntegrationTestFixture fixture) : IAsyncLifetime
{
    private const string Catalog = "/api/common-data/system-catalog";

    public async Task InitializeAsync()
    {
        await fixture.ResetDatabaseAsync();
        await ClassificationSeed.ProjectAsync(fixture);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task CatalogReadIncludesTypeNamesAndArchivedGroupsWithoutSchemaPermission()
    {
        var seed = new WorkTypeSeed(fixture);
        var ordinary = await seed.TypeAsync("ГруппаТестов", "Группа тестов");
        var regular = await seed.RecordAsync(ordinary.Id, "Обычная группа");
        var root = ClassificationGroupRows.Create(ClassificationTrees.WorkType, "Корень", null);
        var archivedId = Guid.NewGuid();
        var unknown = DomainObject.Create(Guid.NewGuid(), "Без типа", JsonDocument.Parse("{}"), CatalogScope.System, null);
        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = DateTimeOffset.UtcNow;
            db.DomainObjects.AddRange(root, unknown, DomainObject.Restore(archivedId, ClassificationTrees.GroupTypeId, "Ветвь",
                ClassificationTrees.GroupData(ClassificationTrees.WorkType, root.Id), CatalogScope.System, null,
                now, now, [], now));
            await db.SaveChangesAsync();
        }

        using var reader = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.CatalogRead);
        var read = (await reader.GetFromJsonAsync<CatalogView>(Catalog))!;
        Assert.Contains(read.Entries, x => x.Id == regular.Id);
        Assert.Contains(read.Entries, x => x.Id == archivedId && x.Archived);
        Assert.DoesNotContain(read.Entries, x => x.Id == unknown.Id);
        Assert.Contains(read.Types, x => x.Id == ordinary.Id && x.Name == "Группа тестов" && !x.Managed);
        Assert.Contains(read.Types, x => x.Id == ClassificationTrees.GroupTypeId && x.Name == "Группа" && x.Managed);
        Assert.All(read.Types, type => Assert.Null(type.EditEditor));
        Assert.Empty(read.CreateTypeIds);
        var child = Assert.Single(read.Groups, group => group.Id == archivedId);
        Assert.Equal(root.Id, child.ParentId);
        Assert.Equal(new[] { "Корень", "Ветвь" }, child.Path);
        Assert.All(read.Groups, group => Assert.Null(group.EditEditor));
        Assert.All(read.Trees, tree => Assert.Null(tree.CreateEditor));
        using var fullTypes = await reader.GetAsync("/api/document-types");
        Assert.Equal(HttpStatusCode.Forbidden, fullTypes.StatusCode);
        using var withoutRead = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesRead);
        using var forbidden = await withoutRead.GetAsync(Catalog);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }

    [Theory]
    [InlineData(CoreRecordTypes.EmployeeCode, CorePermissions.EmployeesEdit)]
    [InlineData(CoreRecordTypes.WorkTypeCode, CorePermissions.WorkTypesEdit)]
    [InlineData(CoreRecordTypes.WorkVariantCode, CorePermissions.WorkTypesEdit)]
    public async Task TypeReadsAndCatalogAgreeOnTheExactRootAndItsSubtype(string code, string permission)
    {
        var seed = new WorkTypeSeed(fixture);
        var ordinary = await seed.TypeAsync(code.ToLowerInvariant(), "Одноимённый тип");
        var root = await seed.TypeAsync(code, "Точный корень");
        var subtype = await seed.TypeAsync(code + "Подтип", "Подтип", parentId: root.Id);
        await seed.RecordAsync(subtype.Id, "Запись подтипа");
        await seed.RecordAsync(ordinary.Id, "Обычная запись");
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesRead,
            CorePermissions.CatalogRead, CorePermissions.CatalogEdit, permission);

        const string path = "/api/document-types";
        var types = (await editor.GetFromJsonAsync<JsonElement[]>(path + "?kind=Composite"))!;
        foreach (var type in new[] { ordinary, root, subtype })
        {
            var selected = Assert.Single(types, item => item.GetProperty("id").GetGuid() == type.Id);
            var individual = await editor.GetFromJsonAsync<JsonElement>($"{path}/{type.Id}");
            var expectedCode = type == ordinary && code == CoreRecordTypes.EmployeeCode ? null : code;
            foreach (var view in new[] { selected, individual })
            {
                Assert.Equal(expectedCode, view.GetProperty("ownDoorCode").GetString());
                Assert.Equal(expectedCode is null ? null : (type == ordinary ? ordinary.Id : root.Id).ToString(),
                    view.GetProperty("ownDoorRootId").GetString());
                Assert.Equal(expectedCode is null ? null : root.Id.ToString(),
                    view.GetProperty("ownDoorPreferredRootId").GetString());
            }
        }

        var catalog = (await editor.GetFromJsonAsync<CatalogView>(Catalog))!;
        Assert.Contains(catalog.Types, type => type.Id == subtype.Id && type.EditEditor == code);
        Assert.Contains(catalog.Types, type => type.Id == ordinary.Id
            && type.EditEditor == (code == CoreRecordTypes.EmployeeCode ? "default" : code));
        Assert.Contains(subtype.Id, catalog.CreateTypeIds);
        if (code == CoreRecordTypes.WorkTypeCode)
        {
            Assert.Equal(root.Id, catalog.WorkTypeRootId);
            Assert.DoesNotContain(ordinary.Id, catalog.WorkTypeTypeIds);
            Assert.Contains(ordinary.Id, catalog.WorkTypeRecordTypeIds);
            Assert.Contains(subtype.Id, catalog.WorkTypeRecordTypeIds);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmployeeDirectoryUnderWorkTypesKeepsItsOwnEditorAndWritePermission(bool inlineUnit)
    {
        var seed = new WorkTypeSeed(fixture);
        var (unitType, workType) = await seed.ClassifierAsync(previousSchema: true);
        var metre = await seed.RecordAsync(unitType.Id, "м");
        var piece = await seed.RecordAsync(unitType.Id, "шт");
        var schema = JsonNode.Parse(workType.Schema.RootElement.GetRawText())!;
        schema["fields"]!.AsArray().Insert(0, new JsonObject
        {
            ["key"] = "ЕдиницаУчёта", ["type"] = "complex", ["typeId"] = unitType.Id.ToString(),
        });
        await seed.SendAsync(new UpdateDocumentTypeSchemaCommand(workType.Id, JsonDocument.Parse(schema.ToJsonString())));
        using var configurator = await GrantedSignIn.WithPermissionsAsync(fixture,
            CorePermissions.TypesEdit, CorePermissions.CatalogRead);
        using var employeeEditor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesRead,
            CorePermissions.CatalogRead, CorePermissions.EmployeesRead, CorePermissions.EmployeesEdit);
        using var workEditor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesRead,
            CorePermissions.CatalogRead, CorePermissions.WorkTypesEdit);
        using var generalEditor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.CatalogEdit);

        var personId = await CreateSubtypeAsync(configurator, CoreRecordTypes.PersonCode, workType.Id);
        using var directory = await employeeEditor.PostAsync("/api/employees/directory", null);
        directory.EnsureSuccessStatusCode();
        var types = (await employeeEditor.GetFromJsonAsync<JsonElement[]>("/api/document-types"))!;
        var root = Assert.Single(types, type => type.GetProperty("code").GetString() == CoreRecordTypes.EmployeeCode);
        var rootId = root.GetProperty("id").GetGuid();
        var subtype = await CreateSubtypeAsync(configurator, "Монтажник", rootId);
        Assert.Equal(personId, root.GetProperty("parentId").GetGuid());
        var child = await employeeEditor.GetFromJsonAsync<JsonElement>($"/api/document-types/{subtype}");
        foreach (var shape in new[] { root, child })
        {
            Assert.Equal(CoreRecordTypes.EmployeeCode, shape.GetProperty("ownDoorCode").GetString());
            Assert.Equal(rootId, shape.GetProperty("ownDoorRootId").GetGuid());
        }

        var unitReference = WorkTypeSeed.Ref(metre);
        var savedUnit = inlineUnit ? new Dictionary<string, object?>() : unitReference;
        var card = JsonSerializer.Serialize(new
        {
            ТабельныйНомер = "2385", ЕдиницаИзмерения = savedUnit, ЕдиницаУчёта = WorkTypeSeed.Ref(piece),
        });
        var childData = JsonSerializer.Serialize(new { ТабельныйНомер = "2386", ЕдиницаИзмерения = unitReference });
        using var rootCreated = await employeeEditor.PostAsJsonAsync("/api/employees", new { displayName = "Павел", data = card });
        using var childCreated = await employeeEditor.PostAsJsonAsync("/api/employees",
            new { compositeTypeId = subtype, displayName = "Пётр", data = childData });
        rootCreated.EnsureSuccessStatusCode();
        childCreated.EnsureSuccessStatusCode();
        var rootRecord = await rootCreated.Content.ReadFromJsonAsync<JsonElement>();
        var childRecord = await childCreated.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(rootId, rootRecord.GetProperty("compositeTypeId").GetGuid());
        Assert.Equal(subtype, childRecord.GetProperty("compositeTypeId").GetGuid());

        var allowed = (await employeeEditor.GetFromJsonAsync<CatalogView>(Catalog))!;
        var denied = (await workEditor.GetFromJsonAsync<CatalogView>(Catalog))!;
        Assert.Equal(workType.Id, allowed.WorkTypeRootId);
        var inventory = await configurator.GetFromJsonAsync<CoreCatalogInventory[]>("/api/document-types/core-catalog-inventory");
        var workInventory = Assert.Single(inventory!, item => item.RootId == workType.Id);
        Assert.Equal(0, workInventory.OutgoingReferences);
        Assert.Empty(workInventory.Units);
        Assert.Equal(inlineUnit ? "Поле «ЕдиницаИзмерения»: карточек без допустимой ссылки на единицу — 1." : null,
            workInventory.Reason);
        foreach (var typeId in new[] { rootId, subtype })
        {
            Assert.Contains(typeId, allowed.CreateTypeIds);
            Assert.DoesNotContain(typeId, denied.CreateTypeIds);
            Assert.DoesNotContain(typeId, allowed.WorkTypeTypeIds);
            Assert.DoesNotContain(workInventory.Types, item => item.Id == typeId);
            var available = Assert.Single(allowed.Types, type => type.Id == typeId);
            Assert.Equal(CoreRecordTypes.EmployeeCode, available.EditEditor);
            Assert.Equal(CoreRecordTypes.EmployeeCode, available.DeleteEditor);
            Assert.Equal(CoreRecordTypes.EmployeeCode, available.ArchiveEditor);
            Assert.Equal(CoreRecordTypes.EmployeeCode, available.UnarchiveEditor);
            var unavailable = Assert.Single(denied.Types, type => type.Id == typeId);
            Assert.Null(unavailable.EditEditor);
            Assert.Null(unavailable.DeleteEditor);
            Assert.Null(unavailable.ArchiveEditor);
            Assert.Null(unavailable.UnarchiveEditor);
        }

        var childId = childRecord.GetProperty("id").GetGuid();
        var version = childRecord.GetProperty("version").GetString()!;
        using var refused = await workEditor.PostAsJsonAsync("/api/work-types",
            new { compositeTypeId = subtype, displayName = "Чужая карточка", data = card });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        using var refusedArchive = await generalEditor.PostAsync($"/api/common-data/{childId}/archive", null);
        Assert.Equal(HttpStatusCode.Conflict, refusedArchive.StatusCode);
        Assert.Equal("/api/employees", (await refusedArchive.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("door").GetString());
        foreach (var (caller, path, status) in new[]
        {
            (workEditor, $"/api/work-types/{childId}", HttpStatusCode.NotFound),
            (workEditor, $"/api/employees/{childId}", HttpStatusCode.Forbidden),
            (employeeEditor, $"/api/employees/{childId}", HttpStatusCode.OK),
        })
        {
            using var update = new HttpRequestMessage(HttpMethod.Put, path)
            {
                Content = JsonContent.Create(new { displayName = "Пётр Петров", data = childData }),
            };
            update.Headers.TryAddWithoutValidation("If-Match", version);
            using var response = await caller.SendAsync(update);
            Assert.Equal(status, response.StatusCode);
        }

        if (inlineUnit) return;

        var previousRoot = await seed.TypeAsync(workType.Code.ToLowerInvariant(), "Прежний корень", parentId: workType.Id);
        var previousWork = await seed.RecordAsync(previousRoot.Id, "Монтаж", JsonSerializer.Serialize(new
        {
            Код = "01", Наименование = "Монтаж",
            ЕдиницаИзмерения = unitReference, ЕдиницаУчёта = WorkTypeSeed.Ref(piece),
        }));
        using var scope = fixture.Services.CreateScope();
        var port = scope.ServiceProvider.GetRequiredService<IModuleWorkTypes>();
        Assert.Equal(piece.Id, Assert.Single((await port.GetAsync([previousWork.Id]))!).UnitId);
        var deferred = await configurator.GetFromJsonAsync<CoreCatalogInventory[]>("/api/document-types/core-catalog-inventory");
        var deferredWork = Assert.Single(deferred!, item => item.RootId == workType.Id);
        Assert.DoesNotContain(deferredWork.Types, item => item.Id == previousRoot.Id);
        Assert.Equal("Проекция изменила бы действующую единицу вида работы. Требуется предварительная сверка.",
            deferredWork.Reason);
        Assert.Equal(piece.Id, Assert.Single((await port.GetAsync([previousWork.Id]))!).UnitId);
    }

    private static async Task<Guid> CreateSubtypeAsync(HttpClient client, string code, Guid parentId)
    {
        using var response = await client.PostAsJsonAsync("/api/document-types", new
        {
            name = code, code, parentId, kind = "Composite", schema = """{"fields":[]}""", module = "core",
        });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    [Fact]
    public async Task GeneralWriterAndWorkEditorGetDifferentEditorCapabilities()
    {
        var seed = new WorkVariantSeed(fixture);
        var (variant, workType, _) = await seed.SetUpAsync();
        await seed.VariantAsync(variant, workType, "Вариант");
        var ordinary = await seed.Types.TypeAsync("CustomGroup", "Группа тестов");
        await seed.Types.RecordAsync(ordinary.Id, "Карточка");
        var group = ClassificationGroupRows.Create(ClassificationTrees.WorkType, "Работы", null);
        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.DomainObjects.Add(group);
            await db.SaveChangesAsync();
        }

        using var writer = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.CatalogRead,
            CorePermissions.CatalogEdit, CorePermissions.TypesRead);
        var general = (await writer.GetFromJsonAsync<CatalogView>(Catalog))!;
        Assert.Equal("default", Assert.Single(general.Types, type => type.Id == ordinary.Id).EditEditor);
        Assert.Contains(ordinary.Id, general.CreateTypeIds);
        Assert.DoesNotContain(ClassificationTrees.GroupTypeId, general.CreateTypeIds);
        var variantSummary = Assert.Single(general.Types, type => type.Id == variant.Id);
        Assert.Null(variantSummary.EditEditor);
        Assert.Null(variantSummary.DeleteEditor);
        Assert.Null(variantSummary.ArchiveEditor);
        Assert.Equal("default", variantSummary.UnarchiveEditor);
        var groupSummary = Assert.Single(general.Types, type => type.Id == ClassificationTrees.GroupTypeId);
        Assert.Null(groupSummary.DeleteEditor);
        Assert.Null(groupSummary.ArchiveEditor);
        Assert.Null(groupSummary.UnarchiveEditor);
        Assert.Null(Assert.Single(general.Groups, node => node.Id == group.Id).EditEditor);

        using var worker = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.CatalogRead,
            CorePermissions.WorkTypesEdit, CorePermissions.TypesRead);
        var specialized = (await worker.GetFromJsonAsync<CatalogView>(Catalog))!;
        Assert.Equal(CoreRecordTypes.WorkVariantCode, Assert.Single(specialized.Types, type => type.Id == variant.Id).EditEditor);
        Assert.Equal("classification-group", Assert.Single(specialized.Groups, node => node.Id == group.Id).EditEditor);
        Assert.Equal(ClassificationTrees.WorkType, Assert.Single(specialized.Trees, tree => tree.CreateEditor is not null).Code);
    }

    [Fact]
    public async Task UnregisteredSharedModuleTypeUsesGeneralEditorWithoutModulePermission()
    {
        var type = DocumentType.Create("Статья вне строек", CostsRecordTypes.ArticleCode, DocumentTypeKind.Composite, null,
            JsonDocument.Parse("""{"fields":[]}"""), "costs", TypeVisibility.Shared);
        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.DocumentTypes.Add(type);
            await db.SaveChangesAsync();
        }
        await new WorkTypeSeed(fixture).RecordAsync(type.Id, "Склад");

        using var writer = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.CatalogRead,
            CorePermissions.CatalogEdit, CorePermissions.TypesRead);
        var view = (await writer.GetFromJsonAsync<CatalogView>(Catalog))!;
        var summary = Assert.Single(view.Types, item => item.Id == type.Id);
        Assert.False(summary.Managed);
        Assert.Equal("default", summary.EditEditor);
        Assert.Equal("default", summary.DeleteEditor);
        Assert.Null(summary.ArchiveEditor);
        Assert.Equal("default", summary.UnarchiveEditor);
        Assert.Contains(type.Id, view.CreateTypeIds);
    }

    [Fact]
    public async Task DirectoryFamilyAndRecordActionsDoNotRequireSchemaPermission()
    {
        var seed = new WorkTypeSeed(fixture);
        var (_, workType) = await seed.ClassifierAsync();
        var childType = await seed.TypeAsync("ВидРаботыПодтип", "Подтип вида работ", parentId: workType.Id);
        await seed.RecordAsync(childType.Id, "Подготовка");
        var ordinary = await seed.TypeAsync("TestRegular", "Обычная запись");
        var regular = await seed.RecordAsync(ordinary.Id, "Запись");

        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.CatalogRead,
            CorePermissions.CatalogEdit);
        var view = (await editor.GetFromJsonAsync<CatalogView>(Catalog))!;
        Assert.Equal(workType.Id, view.WorkTypeRootId);
        Assert.Contains(workType.Id, view.WorkTypeTypeIds);
        Assert.Contains(childType.Id, view.WorkTypeTypeIds);
        Assert.DoesNotContain(view.Entries, x => x.CompositeTypeId == workType.Id);
        Assert.DoesNotContain(view.Types, type => type.Id == workType.Id);
        var ordinarySummary = Assert.Single(view.Types, item => item.Id == ordinary.Id);
        Assert.Null(ordinarySummary.EditEditor);
        Assert.Equal("default", ordinarySummary.DeleteEditor);
        Assert.Equal("default", ordinarySummary.ArchiveEditor);
        Assert.Equal("default", ordinarySummary.UnarchiveEditor);
        var path = $"/api/common-data/{regular.Id}";
        using var archive = await editor.PostAsync(path + "/archive", null);
        archive.EnsureSuccessStatusCode();
        using var restore = await editor.PostAsync(path + "/unarchive", null);
        restore.EnsureSuccessStatusCode();
        using var delete = await editor.DeleteAsync(path);
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);

        using var workEditor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.CatalogRead,
            CorePermissions.WorkTypesEdit);
        var workView = (await workEditor.GetFromJsonAsync<CatalogView>(Catalog))!;
        var workSummary = Assert.Single(workView.Types, item => item.Id == childType.Id);
        Assert.Null(workSummary.EditEditor);
        Assert.Equal(CoreRecordTypes.WorkTypeCode, workSummary.DeleteEditor);
        Assert.Equal(CoreRecordTypes.WorkTypeCode, workSummary.ArchiveEditor);
        Assert.Equal(CoreRecordTypes.WorkTypeCode, workSummary.UnarchiveEditor);
    }

    [Fact]
    public async Task DisabledModuleRecordStaysVisibleAndCannotUseGeneralCreateOrUpdate()
    {
        var probe = new CatalogEditorProbe();
        var registry = fixture.Services.GetRequiredService<ModuleRegistry>();
        using var host = fixture.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddSingleton(new ModuleRegistry(registry.Enabled, [.. registry.Disabled, probe]))));
        using var editor = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.CatalogRead,
            CorePermissions.CatalogEdit, CorePermissions.TypesRead);
        var type = DocumentType.Create("Запись модуля", probe.RecordTypes[0].Code, DocumentTypeKind.Composite, null,
            JsonDocument.Parse("""{"fields":[]}"""), probe.Code, TypeVisibility.Shared);
        var record = DomainObject.Create(type.Id, "Карточка модуля", JsonDocument.Parse("{}"), CatalogScope.System, null);
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.DocumentTypes.Add(type);
            db.DomainObjects.Add(record);
            await db.SaveChangesAsync();
        }

        var view = (await editor.GetFromJsonAsync<CatalogView>(Catalog))!;
        Assert.Contains(view.Entries, row => row.Id == record.Id);
        var summary = Assert.Single(view.Types, item => item.Id == type.Id);
        Assert.True(summary.Managed);
        Assert.Null(summary.EditEditor);
        Assert.Null(summary.DeleteEditor);
        Assert.Null(summary.ArchiveEditor);
        Assert.Null(summary.UnarchiveEditor);
        Assert.DoesNotContain(type.Id, view.CreateTypeIds);
        using var create = await editor.PostAsJsonAsync("/api/common-data", new
        {
            compositeTypeId = type.Id, displayName = "Общий путь", data = "{}", scope = "System"
        });
        Assert.Equal(HttpStatusCode.Conflict, create.StatusCode);
        using var update = new HttpRequestMessage(HttpMethod.Put, $"/api/common-data/{record.Id}")
        {
            Content = JsonContent.Create(new { displayName = "Подмена", data = "{}" }),
        };
        update.Headers.TryAddWithoutValidation("If-Match", record.Version);
        using var response = await editor.SendAsync(update);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    private sealed record CatalogView(Entry[] Entries, Guid[] CreateTypeIds, TypeView[] Types, Group[] Groups, Tree[] Trees,
        Guid? WorkTypeRootId, Guid[] WorkTypeTypeIds, Guid[] WorkTypeRecordTypeIds);
    private sealed record Entry(Guid Id, bool Archived, Guid CompositeTypeId);
    private sealed record TypeView(Guid Id, string Name, bool Managed, string? EditEditor,
        string? DeleteEditor, string? ArchiveEditor, string? UnarchiveEditor);
    private sealed record Group(Guid Id, Guid? ParentId, string[] Path, string? EditEditor);
    private sealed record Tree(string Code, string? CreateEditor);

    private sealed class CatalogEditorProbe : IAppModule
    {
        private const string Edit = "probe.catalog.edit";
        public string Code => "probe";
        public string Title => "Пробный модуль";
        public IReadOnlyList<AppPermission> Permissions => [new(Edit, "Правка записи", "Записи пробного модуля")];
        public IReadOnlyList<string> RoutePrefixes => [];
        public IReadOnlyList<ModuleRecordType> RecordTypes =>
        [
            new("ProbeCatalogRecord", "Запись модуля", ModuleSchemaLevel.Closed, [], Kind: ModuleTypeKind.Composite)
            {
                CatalogEditor = new("probe/custom-form", Edit),
            },
        ];

        public void RegisterServices(IServiceCollection services, IConfiguration configuration) { }
        public void MapEndpoints(IEndpointRouteBuilder endpoints) { }
        public Task InitializeAsync(IServiceProvider services, CancellationToken ct) => Task.CompletedTask;
    }
}
