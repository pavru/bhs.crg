using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Api.Modules;
using BHS.CRG.Application.Schema;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using BHS.CRG.Application.Catalog;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.Documents;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Modules;
using BHS.CRG.Tests.Support;
using Mediator;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

[Collection("Integration")]
public sealed class ManagedFieldTypeTests(IntegrationTestFixture fixture) : IAsyncLifetime
{
    internal static PrimitiveTypeDeclaration Primitive(string module = "work") => new(
        Guid.NewGuid(), "managed-field", "Тип владельца", module, SchemaEditLevel.Extendable, null, null,
        "string", JsonSerializer.Deserialize<JsonElement>("{}"), []);

    internal static EnumTypeDeclaration Enumeration(string module = "work", SchemaEditLevel level = SchemaEditLevel.Open) => new(
        Guid.NewGuid(), "managed-options", "Список владельца", module, level, null, null, [new("system", "Системное")]);

    public Task InitializeAsync() => fixture.ResetDatabaseAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task ProjectionGuardsDefinitionAndKeepsDisabledTypeReadable()
    {
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();
        var registry = scope.ServiceProvider.GetRequiredService<ModuleRegistry>();
        var enabled = registry.Enabled[0].Code;
        var disabled = registry.Disabled[0].Code;
        var primitive = Primitive(disabled);
        var enumeration = Enumeration(enabled);

        await FieldTypeProjector.ProjectAsync(db, [primitive, enumeration], default);
        await FieldTypeProjector.ProjectAsync(db, [primitive, enumeration], default);
        var user = await mediator.Send(new CreatePrimitiveTypeCommand("Обычный тип", "ordinary", "string", null, JsonDocument.Parse("{}")));

        using var reader = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesRead);
        var primitives = (await reader.GetFromJsonAsync<JsonElement[]>("/api/primitive-types"))!;
        var saved = Assert.Single(primitives, row => row.GetProperty("id").GetGuid() == primitive.Id);
        Assert.Equal(disabled, saved.GetProperty("module").GetString());
        Assert.Equal("Extendable", saved.GetProperty("editLevel").GetString());
        Assert.True(saved.GetProperty("isSystemManaged").GetBoolean());
        Assert.False(saved.GetProperty("definitionEditable").GetBoolean());
        var ordinary = Assert.Single(primitives, row => row.GetProperty("id").GetGuid() == user.Id);
        Assert.Equal("core", ordinary.GetProperty("module").GetString());
        Assert.False(ordinary.GetProperty("isSystemManaged").GetBoolean());
        Assert.True(ordinary.GetProperty("definitionEditable").GetBoolean());

        var options = Assert.Single((await reader.GetFromJsonAsync<JsonElement[]>("/api/enum-types"))!);
        Assert.Equal(enabled, options.GetProperty("module").GetString());
        Assert.Equal("Open", options.GetProperty("editLevel").GetString());
        Assert.True(options.GetProperty("supportsValueExtensions").GetBoolean());
        Assert.Equal("system", options.GetProperty("protectedValueCodes")[0].GetString());

        await Assert.ThrowsAsync<InvalidRequestException>(() =>
            mediator.Send(new SetPrimitiveTypeGroupCommand(primitive.Id, "Запрещено")).AsTask());
        await Assert.ThrowsAsync<InvalidRequestException>(() =>
            mediator.Send(new UpdatePrimitiveTypeCommand(primitive.Id, "Подмена", primitive.Code, null, JsonDocument.Parse("{}"), [])).AsTask());
        await Assert.ThrowsAsync<ConflictException>(() => mediator.Send(new DeletePrimitiveTypeCommand(primitive.Id)).AsTask());
        await Assert.ThrowsAsync<InvalidRequestException>(() =>
            mediator.Send(new SetEnumTypeGroupCommand(enumeration.Id, "Запрещено")).AsTask());
        await Assert.ThrowsAsync<InvalidRequestException>(() =>
            mediator.Send(new UpdateEnumTypeCommand(enumeration.Id, "Подмена", enumeration.Code, null, JsonDocument.Parse("[]"))).AsTask());
        await Assert.ThrowsAsync<ConflictException>(() => mediator.Send(new DeleteEnumTypeCommand(enumeration.Id)).AsTask());
        await Assert.ThrowsAsync<ConflictException>(() =>
            FieldTypeProjector.ProjectAsync(db, [enumeration with { Id = Guid.NewGuid() }], default));
    }

    [Fact]
    public async Task NewFieldTypeDependenciesRequireOwnerAndExistingDefinition()
    {
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();
        var spec = Enumeration("work");
        await FieldTypeProjector.ProjectAsync(db, [spec], default);
        var schema = JsonDocument.Parse($$"""{"fields":[{"key":"status","type":"enum","typeId":"{{spec.Id}}"}]}""");
        await Assert.ThrowsAsync<ConflictException>(() => mediator.Send(new CreateDocumentTypeCommand(
            "Новая схема ядра", "new-core-record", DocumentTypeKind.Composite, null, schema)).AsTask());
        var sameOwner = await mediator.Send(new CreateDocumentTypeCommand(
            "Новая схема модуля", "new-work-record", DocumentTypeKind.Composite, null, schema, "work"));
        Assert.Equal("work", sameOwner.Module);
        await Assert.ThrowsAsync<ConflictException>(() =>
            mediator.Send(new SetDocumentTypeOwnerCommand(sameOwner.Id, TypeOwner.Core)).AsTask());

        var legacy = DocumentType.Create("Старая схема", "old-core-record", DocumentTypeKind.Composite,
            null, schema, TypeOwner.Core, TypeVisibility.Shared);
        db.DocumentTypes.Add(legacy);
        await db.SaveChangesAsync();
        var touched = JsonDocument.Parse($$"""{"fields":[{"key":"status","type":"enum","typeId":"{{spec.Id}}","title":"Статус"}]}""");
        await mediator.Send(new UpdateDocumentTypeSchemaCommand(legacy.Id, touched));
        var absent = JsonDocument.Parse($$"""{"groups":[{"fields":[{"key":"inv","type":"primitive","typeId":"{{Guid.NewGuid()}}"}]}]}""");
        await Assert.ThrowsAsync<ConflictException>(() =>
            mediator.Send(new UpdateDocumentTypeSchemaCommand(legacy.Id, absent)).AsTask());

        var declaration = CoreRecordTypes.ClassificationGroup;
        await Assert.ThrowsAsync<ConflictException>(() =>
            mediator.Send(new ProjectModuleTypeCommand(declaration)).AsTask());
    }

    [Fact]
    public async Task GeneralValuesRouteChecksPermissionsVersionAndDisabledModule()
    {
        await ClassificationSeed.ProjectAsync(fixture);
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var disabled = scope.ServiceProvider.GetRequiredService<ModuleRegistry>().Disabled[0].Code;
        var spec = Enumeration(disabled);
        await FieldTypeProjector.ProjectAsync(db, [spec], default);
        var definitions = await db.EnumTypes.ToDictionaryAsync(type => type.Id);
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesEdit);
        using var reader = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesRead);
        var version = definitions[ClassificationTrees.EnumId].Version;
        using var forbidden = await AddAsync(reader, ClassificationTrees.EnumId, version, "no-write");
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        using var missing = await AddAsync(editor, ClassificationTrees.EnumId, null, "missing");
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        using var saved = await AddAsync(editor, ClassificationTrees.EnumId, version, "new-option");
        saved.EnsureSuccessStatusCode();
        using var stale = await AddAsync(editor, ClassificationTrees.EnumId, version, "old-version");
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using var disabledWrite = await AddAsync(editor, spec.Id, definitions[spec.Id].Version, "disabled");
        Assert.Equal(HttpStatusCode.Forbidden, disabledWrite.StatusCode);
    }

    [Fact]
    public async Task ModuleDeclarationsProjectBeforeTheirSchemaAndSkipDisabledModules()
    {
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var optionId = Guid.NewGuid();
        var primitiveId = Guid.NewGuid();
        var disabledId = Guid.NewGuid();
        var enabled = new FieldTypeProbeModule("probe",
        [
            new ModuleEnumType(optionId, "probe-list", "Перечисление модуля", [new("default", "По умолчанию")],
                Level: ModuleSchemaLevel.Open),
            new ModulePrimitiveType(primitiveId, "probe-field", "Тип поля модуля", "string", "{}"),
        ], [new("probe-record", "Тип записи модуля", ModuleSchemaLevel.Closed,
        [
            new("option", "Вариант", "enum", Target: "probe-list"),
            new("value", "Значение", "primitive", Target: "probe-field"),
        ])]);
        var disabled = new FieldTypeProbeModule("probe-disabled",
            [new ModuleEnumType(disabledId, "probe-disabled-list", "Перечисление отключённого модуля", [])], []);
        using var services = new ServiceCollection()
            .AddSingleton(new ModuleRegistry([enabled], [disabled]))
            .AddSingleton(db)
            .AddSingleton(scope.ServiceProvider.GetRequiredService<IMediator>())
            .AddSingleton(scope.ServiceProvider.GetRequiredService<IRepository<DocumentType>>())
            .AddSingleton(scope.ServiceProvider.GetRequiredService<TagCatalog>())
            .AddLogging()
            .BuildServiceProvider();

        await services.ProjectModuleTypesAsync();
        await services.ProjectModuleTypesAsync();

        var saved = await db.EnumTypes.SingleAsync(type => type.Id == optionId);
        Assert.Equal(enabled.Code, saved.Module);
        Assert.Equal(SchemaEditLevel.Open, saved.EditLevel);
        Assert.True(saved.SupportsValueExtensions);
        Assert.True((await db.PrimitiveTypes.SingleAsync(type => type.Id == primitiveId)).IsSystemManaged);
        Assert.False(await db.EnumTypes.AnyAsync(type => type.Id == disabledId));
        var record = await db.DocumentTypes.SingleAsync(type => type.Code == "probe-record");
        var fields = DocumentTypeSchemaReader.EffectiveFields(record.Id, new Dictionary<Guid, DocumentType> { [record.Id] = record });
        Assert.Equal(optionId, fields.Single(field => field.Key == "option").TypeId);
        Assert.Equal(primitiveId, fields.Single(field => field.Key == "value").TypeId);
    }

    private sealed class FieldTypeProbeModule(
        string code, IReadOnlyList<ModuleFieldType> fieldTypes, IReadOnlyList<ModuleRecordType> recordTypes) : IAppModule
    {
        public string Code => code;
        public string Title => code;
        public IReadOnlyList<AppPermission> Permissions => [];
        public IReadOnlyList<string> RoutePrefixes => [];
        public IReadOnlyList<ModuleFieldType> FieldTypes => fieldTypes;
        public IReadOnlyList<ModuleRecordType> RecordTypes => recordTypes;

        public void RegisterServices(IServiceCollection services, IConfiguration configuration) { }
        public void MapEndpoints(IEndpointRouteBuilder endpoints) { }
        public Task InitializeAsync(IServiceProvider services, CancellationToken ct) => Task.CompletedTask;
    }
    private static async Task<HttpResponseMessage> AddAsync(HttpClient client, Guid id, string? version, string code)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/enum-types/{id}/values")
        {
            Content = JsonContent.Create(new { code, label = code }),
        };
        if (version is not null) request.Headers.TryAddWithoutValidation("If-Match", version);
        return await client.SendAsync(request);
    }
}
