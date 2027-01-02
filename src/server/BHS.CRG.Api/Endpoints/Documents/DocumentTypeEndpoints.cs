using System.Security.Claims;
using BHS.CRG.Api.Auth;
using BHS.CRG.Api.Endpoints.Core;
using BHS.CRG.Modules;
using System.Text.Json;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Generation;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Schema;
using Mediator;

namespace BHS.CRG.Api.Endpoints.Documents;

public static class DocumentTypeEndpoints
{
    public static void MapDocumentTypeEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/document-types").RequireAuthorization(AppPolicies.Permission(CorePermissions.TypesRead));
        var admin = app.MapGroup("/api/document-types").RequireAuthorization(AppPolicies.Permission(CorePermissions.TypesEdit));
        admin.MapGet("/core-catalog-transition/{catalog}", CoreCatalogTransitionEndpoint.ReadAsync)
            .RequireAuthorization(AppPolicies.Permission(CorePermissions.CatalogRead));
        admin.MapPost("/core-catalog-transition/{catalog}/decisions", CoreCatalogTransitionEndpoint.SaveAsync)
            .RequireAuthorization(AppPolicies.Permission(CorePermissions.CatalogRead))
            .RequireAuthorization(AppPolicies.Permission(CorePermissions.UnitsEdit));

        g.MapGet("/", async (string? kind, IMediator m, IDocumentTypeCapabilities capabilities,
            ClaimsPrincipal user, IUserPermissions permissions, CancellationToken ct) =>
        {
            DocumentTypeKind? filter = kind switch
            {
                "Document"  => DocumentTypeKind.Document,
                "Composite" => DocumentTypeKind.Composite,
                _           => null,
            };
            var types = await m.Send(new ListDocumentTypesQuery());
            var fields = ClassificationMembershipField.ForTypes(types);
            var byId = types.ToDictionary(type => type.Id);
            var doors = OwnDoorTypes.Select(types);
            var units = WorkTypeEndpoints.UnitTypes(types);
            var grants = await permissions.ForAsync(user, ct);
            var canEdit = grants.Contains(CorePermissions.TypesEdit);
            var canPurge = grants.Contains(CorePermissions.CatalogPurge);
            var restrictedUnits = canPurge && !grants.Contains(CorePermissions.UnitsEdit) ? UnitCatalogWrites.Family(types) : null;
            return Results.Ok(types.Where(dt => filter is null || dt.Kind == filter)
                .Select(dt => TypeView(dt, capabilities, canEdit, fields.GetValueOrDefault(dt.Id) ?? [], byId,
                    doors, types, units, canPurge && restrictedUnits?.Contains(dt.Id) != true)));
        });

        g.MapGet("/{id:guid}", async (Guid id, IMediator m, IDocumentTypeCapabilities capabilities,
            ClaimsPrincipal user, IUserPermissions permissions, CancellationToken ct) =>
        {
            var dt = await m.Send(new GetDocumentTypeQuery(id));
            if (dt is null) return Results.NotFound();
            var types = await m.Send(new ListDocumentTypesQuery());
            var fields = ClassificationMembershipField.ForTypes(types);
            var canEdit = (await permissions.ForAsync(user, ct)).Contains(CorePermissions.TypesEdit);
            return Results.Ok(TypeView(dt, capabilities, canEdit, fields.GetValueOrDefault(dt.Id) ?? [],
                types.ToDictionary(type => type.Id), OwnDoorTypes.Select(types), types, WorkTypeEndpoints.UnitTypes(types)));
        });

        admin.MapPost("/", async (CreateTypeRequest req, ModuleRegistry modules, IMediator m, IDocumentTypeCapabilities capabilities) =>
        {
            var kind = req.Kind switch
            {
                "Composite" => DocumentTypeKind.Composite,
                _           => DocumentTypeKind.Document,
            };
            if (!TryOwner(req.Module, modules, out var owner, out var refusal)) return refusal;
            try
            {
                return Results.Ok(await WrittenTypeViewAsync(await m.Send(new CreateDocumentTypeCommand(
                    req.Name, req.Code, kind, req.ParentId, JsonDocument.Parse(req.Schema),
                    owner, req.IsAbstract)), m, capabilities));
            }
            catch (ConflictException ex) { return Results.Conflict(new { error = ex.Message }); }
        });

        // Передача типа другому владельцу (ТЗ CORE-30). Владельца существующим типам расставила
        // миграция по явному списку, а список — по смыслу: справочник, заведённый человеком, мог
        // оказаться не у того владельца, и без этого адреса чинить это было бы нечем.
        admin.MapPut("/{id:guid}/module", async (Guid id, SetModuleRequest req, ModuleRegistry modules, IMediator m, IDocumentTypeCapabilities capabilities) =>
        {
            if (!TryOwner(req.Module, modules, out var owner, out var refusal)) return refusal;
            try { return Results.Ok(await WrittenTypeViewAsync(await m.Send(new SetDocumentTypeOwnerCommand(id, owner)), m, capabilities)); }
            catch (ConflictException ex) { return Results.Conflict(new { error = ex.Message }); }
            catch (NotFoundException) { return Results.NotFound(); }
        });

        admin.MapPut("/{id:guid}", async (Guid id, UpdateTypeRequest req, IMediator m, IDocumentTypeCapabilities capabilities) =>
        {
            try { return Results.Ok(await WrittenTypeViewAsync(await m.Send(new UpdateDocumentTypeCommand(id, req.Name, req.Code, req.ParentId)), m, capabilities)); }
            catch (ConflictException ex) { return Results.Conflict(new { error = ex.Message }); }
        });

        admin.MapPut("/{id:guid}/schema", async (Guid id, UpdateSchemaRequest req, IMediator m, IDocumentTypeCapabilities capabilities) =>
        {
            try
            {
                var saved = await m.Send(new UpdateDocumentTypeSchemaCommand(id, JsonDocument.Parse(req.Schema), req.FieldKeyRenames));
                return Results.Ok(await WrittenTypeViewAsync(saved, m, capabilities));
            }
            catch (ConflictException ex) { return Results.Conflict(new { error = ex.Message }); }
        });

        // Последствия правки полей-идентификаторов (issue #584): изменится ли составной ключ и
        // сколько связок «материал → документ качества» это осиротит. Не мутирует — предпросчёт по
        // черновику схемы, тот же, что уйдёт в PUT /schema.
        admin.MapPost("/{id:guid}/identity-impact", async (Guid id, UpdateSchemaRequest req, IMediator m)
            => Results.Ok(await m.Send(new MaterialIdentityImpactQuery(id, JsonDocument.Parse(req.Schema)))));

        admin.MapGet("/core-catalog-inventory", async (IMediator m, IUserPermissions permissions,
            ClaimsPrincipal user, ModuleRegistry modules, CancellationToken ct) =>
        {
            var canReadDocuments = modules.IsEnabled("id")
                && (await permissions.ForAsync(user, ct)).Contains("id.document.read");
            return Results.Ok(await m.Send(new CoreCatalogInventoryQuery(canReadDocuments), ct));
        }).RequireAuthorization(AppPolicies.Permission(CorePermissions.CatalogRead));

        // Проверка сборки Typst-блоков (issue #309, фаза 2): глобально по всем типам, с draft-overlay
        // редактируемого типа (тело = его несохранённый массив typstRenders). Ловит циклы/дубликаты
        // (граф) + синтаксис (Typst CLI). Не мутирует — только диагностика.
        admin.MapPost("/{id:guid}/validate-typst-blocks", async (Guid id, JsonElement? draftRenders, IMediator m)
            => Results.Ok(await m.Send(new ValidateTypstBlocksQuery(id, draftRenders))));

        admin.MapPut("/{id:guid}/abstract", async (Guid id, SetAbstractRequest req, IMediator m, IDocumentTypeCapabilities capabilities)
            => Results.Ok(await WrittenTypeViewAsync(await m.Send(new SetDocumentTypeAbstractCommand(id, req.IsAbstract)), m, capabilities)));

        admin.MapPut("/{id:guid}/allows-proxy", async (Guid id, SetAllowsProxyRequest req, IMediator m, IDocumentTypeCapabilities capabilities)
            => Results.Ok(await WrittenTypeViewAsync(await m.Send(new SetDocumentTypeAllowsProxyCommand(id, req.AllowsProxy)), m, capabilities)));

        admin.MapPut("/{id:guid}/group", async (Guid id, SetGroupRequest req, IMediator m, IDocumentTypeCapabilities capabilities)
            => Results.Ok(await WrittenTypeViewAsync(await m.Send(new SetDocumentTypeGroupCommand(id, req.Group)), m, capabilities)));

        // Аудит типа (issue #348): расхождения данных существующих инстансов с текущей схемой (read-only).
        admin.MapGet("/{id:guid}/audit", async (Guid id, IMediator m) =>
        {
            try { return Results.Ok(await m.Send(new AuditDocumentTypeQuery(id))); }
            catch (NotFoundException) { return Results.NotFound(); }
        });

        // Применение исправлений аудита (issue #350) — мутирует реквизиты инстансов, атомарно.
        admin.MapPost("/{id:guid}/audit/apply", async (Guid id, ApplyAuditFixesRequest req, IMediator m)
            => Results.Ok(await m.Send(new ApplyAuditFixesCommand(req.Fixes))));

        // Миграция ключа поля в данных инстансов при переименовании ключа в схеме (issue #357).
        admin.MapPost("/{id:guid}/migrate-field-key", async (Guid id, MigrateFieldKeyRequest req, IMediator m) =>
        {
            var r = await m.Send(new MigrateFieldKeyCommand(id, req.OldKey, req.NewKey));
            // «migrated» — прежнее имя поля (число инстансов): клиент читает его с issue #357, и
            // ломать ответ ради стройности незачем. Привязки и шаблоны добавлены рядом (issue #737).
            return Results.Ok(new { migrated = r.Instances, bindings = r.Bindings, templates = r.Templates });
        });

        // Использование типа (issue #275) — проактивный показ «чем занят тип» до попытки удаления.
        admin.MapGet("/{id:guid}/usage", async (Guid id, IMediator m) =>
        {
            try { return Results.Ok(await m.Send(new GetDocumentTypeUsageQuery(id))); }
            catch (NotFoundException) { return Results.NotFound(); }
        });

        admin.MapDelete("/{id:guid}", async (Guid id, IMediator m) =>
        {
            try { await m.Send(new DeleteDocumentTypeCommand(id)); return Results.NoContent(); }
            catch (ConflictException ex) { return Results.Conflict(new { error = ex.Message }); }
        });
    }

    /// <summary>
    /// Владельцем можно назвать ядро или ВКЛЮЧЁННЫЙ модуль. Выключенный отвергается нарочно: тип,
    /// отданный тому, кого на этом экземпляре нет, исчез бы из редактора тем же действием, каким
    /// его отдавали, — и вернуть его было бы нечем, потому что адрес владельца тоже в редакторе.
    ///
    /// ⚠️ Возвращается НЕ пришедшая строка, а объявленный код: сверка идёт без учёта регистра и
    /// краёв, и «ID» или « core » её проходят — а дальше сохранились бы как есть. Дальше их никто
    /// так не сравнивает: и клиент, и правило опоры сверяют коды строго, поэтому тип с владельцем
    /// «ID» пропал бы из редактора при включённом модуле, а правило ядра сочло бы его чужим. Найдено
    /// ревью PR #1002.
    ///
    /// Отказ называет, что можно: список допустимых кодов короткий, и человеку он полезнее, чем
    /// слово «недопустимо».
    /// </summary>
    private static object TypeView(DocumentType dt, IDocumentTypeCapabilities capabilities,
        bool canEdit, IReadOnlyList<ClassificationMembershipField> systemFields,
        IReadOnlyDictionary<Guid, DocumentType> byId, OwnDoorTypes.Selection doors,
        IReadOnlyList<DocumentType> types, IReadOnlyCollection<Guid> units, bool? canPurgeBatch = null)
    {
        var managed = capabilities.IsSystemManaged(dt);
        var protectedKeys = TypeOwnershipRules.ProtectedInheritedFieldKeys(dt, byId);
        var family = doors.ByType.GetValueOrDefault(dt.Id);
        var unitTarget = family?.Door.TypeCode == CoreRecordTypes.WorkTypeCode
            ? WorkTypeKeys.Of(dt, types, units).UnitTypeId : null;
        return new
        {
            dt.Id, dt.Name, dt.Code, dt.Kind, dt.ParentId, dt.IsAbstract, dt.AllowsProxy, dt.Group,
            dt.Module, dt.Storage, dt.EditLevel, dt.Visibility, dt.ReadChannels, dt.Schema, dt.PluginBindings,
            dt.CreatedAt, dt.UpdatedAt, AcceptanceFields = capabilities.SupportsAcceptance(dt),
            IsSystemManaged = managed,
            CanPurgeBatch = canPurgeBatch,
            OwnDoorCode = family?.Door.TypeCode,
            OwnDoorRootId = family?.RootId,
            OwnDoorPreferredRootId = family is null ? null : doors.ByCode.GetValueOrDefault(family.Door.TypeCode)?.RootId,
            WorkTypeUnitTypeId = unitTarget,
            WorkTypeUnitChoiceTypeIds = unitTarget is { } target
                ? CoreDirectories.Descendants(types, [target]).Keys.Where(units.Contains).Order().ToArray() : null,
            DefinitionActions = DocumentTypeDefinitionActions.For(dt, managed, canEdit),
            SystemFields = systemFields,
            ProtectedInheritedFieldKeys = protectedKeys,
            ProtectedLocalFieldJson = canEdit ? ProtectedLocalFieldJson(dt.Schema.RootElement, protectedKeys) : null,
            ProtectedTypeTags = SchemaEditPolicy.ProtectsNomenclatureRole(dt)
                ? new[] { FunctionalTag.RoleNomenclature } : Array.Empty<string>(),
        };
    }

    private static Dictionary<int, string>? ProtectedLocalFieldJson(JsonElement schema, IReadOnlySet<string> protectedKeys)
    {
        if (protectedKeys.Count == 0 || schema.ValueKind != JsonValueKind.Object
            || !schema.TryGetProperty("fields", out var fields) || fields.ValueKind != JsonValueKind.Array)
            return null;

        // В браузере разбор чисел может менять старое объявление ещё до открытия редактора.
        var declarations = fields.EnumerateArray().Select((field, index) => (Field: field, Index: index))
            .Where(entry => entry.Field.ValueKind == JsonValueKind.Object && entry.Field.TryGetProperty("key", out var key)
                && key.ValueKind == JsonValueKind.String && protectedKeys.Contains(key.GetString()!))
            .ToDictionary(entry => entry.Index, entry => entry.Field.GetRawText());
        return declarations.Count == 0 ? null : declarations;
    }

    private static async Task<object> WrittenTypeViewAsync(
        DocumentType type, IMediator mediator, IDocumentTypeCapabilities capabilities)
    {
        var types = await mediator.Send(new ListDocumentTypesQuery());
        var fields = ClassificationMembershipField.ForTypes(types);
        return TypeView(type, capabilities, true, fields.GetValueOrDefault(type.Id) ?? [],
            types.ToDictionary(candidate => candidate.Id), OwnDoorTypes.Select(types), types, WorkTypeEndpoints.UnitTypes(types));
    }

    private static bool TryOwner(string? module, ModuleRegistry modules,
        out string owner, out IResult refusal)
    {
        var allowed = new List<string> { TypeOwner.Core };
        allowed.AddRange(modules.Enabled.Select(m => m.Code));

        var match = string.IsNullOrWhiteSpace(module)
            ? null
            : allowed.FirstOrDefault(c => string.Equals(c, module.Trim(), StringComparison.OrdinalIgnoreCase));

        owner = match ?? string.Empty;
        refusal = Results.BadRequest(new
        {
            error = string.IsNullOrWhiteSpace(module)
                ? "У типа обязан быть владелец: " + string.Join(", ", allowed.Select(c => $"«{c}»")) + "."
                : $"Владелец «{module}» не подходит: на этом экземпляре доступны " +
                  string.Join(", ", allowed.Select(c => $"«{c}»")) + ".",
        });
        return match is not null;
    }

    record CreateTypeRequest(string Name, string Code, string Kind, Guid? ParentId, string Schema, string Module, bool IsAbstract = false);
    record SetModuleRequest(string Module);
    record UpdateTypeRequest(string Name, string Code, Guid? ParentId);
    record UpdateSchemaRequest(string Schema, IReadOnlyList<FieldKeyRename?>? FieldKeyRenames = null);
    record SetAbstractRequest(bool IsAbstract);
    record SetAllowsProxyRequest(bool AllowsProxy);
    record SetGroupRequest(string? Group);
    record ApplyAuditFixesRequest(IReadOnlyList<AuditFix> Fixes);
    record MigrateFieldKeyRequest(string OldKey, string NewKey);
}
