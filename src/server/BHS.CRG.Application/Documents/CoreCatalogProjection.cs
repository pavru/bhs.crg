using System.Text.Json;
using System.Text.Json.Nodes;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.Objects;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Objects;
using BHS.CRG.Domain.Schema;
using Mediator;

namespace BHS.CRG.Application.Documents;

/// <summary>Применяет целевое объявление к одному существующему справочнику.</summary>
public sealed record ProjectCoreCatalogCommand(ModuleTypeSpec Spec) : IRequest<CoreCatalogProjectionResult>;

public sealed record CoreCatalogProjectionResult(bool NeedsCreation, string? Reason = null);

/// <summary>Предварительная проверка справочников ядра по целевым объявлениям.</summary>
public sealed record CoreCatalogInventoryQuery(bool IncludeIncomingReferrers = false)
    : IRequest<IReadOnlyList<CoreCatalogInventory>>;

public sealed record CoreCatalogInventory(
    string Catalog, Guid? RootId, string? Reason, IReadOnlyList<CoreCatalogFamilyMember> Types,
    IReadOnlyList<CoreCatalogUnitValue> Units, int OutgoingReferences, int? IncomingReferrers);

public sealed record CoreCatalogFamilyMember(Guid Id, string Name, DateTimeOffset SchemaVersion,
    IReadOnlyList<string> ExtensionFields, int Active, int Archived);

public sealed record CoreCatalogUnitValue(string Kind, int Active, int Archived);

public sealed partial class CoreCatalogProjectionHandler(
    IRepository<DocumentType> types,
    IRepository<PrimitiveType> primitives,
    IRepository<DomainObject> objects,
    IRepository<QualityDocument> quality,
    IMaterialQualityLinkPresence links,
    IReferenceIndex references,
    TagCatalog tags,
    IMediator mediator)
    : IRequestHandler<CoreCatalogInventoryQuery, IReadOnlyList<CoreCatalogInventory>>,
      IRequestHandler<ProjectCoreCatalogCommand, CoreCatalogProjectionResult>
{
    private const string FieldsProperty = "fields";
    private const string IncompleteFamily =
        "Доступна только часть семейства. Полная предварительная проверка требует доступа ко всем его типам.";

    public async ValueTask<CoreCatalogProjectionResult> Handle(ProjectCoreCatalogCommand command, CancellationToken ct)
    {
        var spec = command.Spec;
        var all = await types.GetAllAsync(ct);
        var (root, reason) = Locate(spec, all);
        if (root is null)
        {
            reason ??= TargetProblem(spec, all);
            return new(reason is null, reason);
        }

        var family = Family(root, all);
        var textPrimitives = spec == CoreRecordTypes.Nomenclature ? await ReadTextPrimitivesAsync(ct) : [];
        var (draft, unitKey, problem) = Plan(spec, root, all, family, textPrimitives);
        using var plannedSchema = draft;
        var dataTypes = DataCheckTypes(spec, root, all, family);
        reason ??= problem ?? VisibilityProblem(dataTypes);
        if (reason is not null || draft is null) return new(false, reason);

        var rows = await ReadRowsAsync(dataTypes, ct);
        reason = await CheckDataAsync(spec, root, draft, unitKey, all, rows, await links.AnyAsync(ct), ct);
        if (reason is not null) return new(false, reason);

        if (TypeOwner.IsCore(root.Module) && root.EditLevel == spec.Level
            && JsonElement.DeepEquals(root.Schema.RootElement, draft.RootElement))
            return new(false);

        root.UpdateSchema(JsonDocument.Parse(draft.RootElement.GetRawText()));
        root.SetOwner(TypeOwner.Core);
        root.SetLevel(spec.Level);
        types.Update(root);
        await types.SaveChangesAsync(ct);
        return new(false);
    }

    public async ValueTask<IReadOnlyList<CoreCatalogInventory>> Handle(CoreCatalogInventoryQuery query, CancellationToken ct)
    {
        var all = await types.GetAllAsync(ct);
        var result = new List<CoreCatalogInventory>();
        var unitTypes = CoreDirectories.ReferenceFamily(all, CoreRecordTypes.UnitCode)?.Keys.ToHashSet() ?? [];
        var knownUnitTypes = CoreDirectories.KnownUnitTypes(all);
        knownUnitTypes.UnionWith(unitTypes);
        var textPrimitives = await ReadTextPrimitivesAsync(ct);
        bool? hasLinks = null;
        foreach (var spec in CoreRecordTypes.All.Where(CoreRecordTypes.IsCatalog))
        {
            var (root, reason) = Locate(spec, all);
            if (root is null)
            {
                reason ??= TargetProblem(spec, all);
                result.Add(new(spec.Code, null, reason, [], [], 0, query.IncludeIncomingReferrers ? 0 : null));
                continue;
            }

            var affectedTypes = Family(root, all);
            var catalogTypes = CoreDirectories.IsSystemDirectory(spec.Code)
                ? CoreDirectories.SystemFamily(all, spec.Code, root.Id).Values.ToArray() : affectedTypes;
            var readableTypes = root.Visibility == TypeVisibility.Shared
                ? catalogTypes.Where(type => type.Visibility == TypeVisibility.Shared).ToArray() : [];
            var (draft, unitKey, problem) = Plan(spec, root, all, affectedTypes, textPrimitives);
            using var plannedSchema = draft;
            // Наследуемые поля могут меняться у типов, чьи карточки обслуживает другой справочник.
            var dataCheckTypes = spec == CoreRecordTypes.Unit ? catalogTypes : affectedTypes;
            problem ??= VisibilityProblem(dataCheckTypes);
            var schemaToCheck = reason is null && problem is null ? draft : null;
            var typesToRead = schemaToCheck is not null ? dataCheckTypes : readableTypes;
            var rows = await ReadRowsAsync(typesToRead, ct);
            if (schemaToCheck is not null)
            {
                hasLinks ??= await links.AnyAsync(ct);
                problem = await CheckDataAsync(spec, root, schemaToCheck, unitKey, all, rows, hasLinks.Value, ct);
            }

            if (typesToRead.Length != readableTypes.Length)
            {
                var readableIds = readableTypes.Select(type => type.Id).ToHashSet();
                rows = rows.Where(row => readableIds.Contains(row.CompositeTypeId)).ToArray();
            }
            var counts = rows.ToLookup(row => row.CompositeTypeId);
            var members = readableTypes.Select(type => new CoreCatalogFamilyMember(type.Id, type.Name, type.UpdatedAt,
                [.. LocalFields(type.Schema.RootElement).Where(field =>
                        !field.TryGetProperty(SchemaFieldOrigin.Property, out var origin)
                        || origin.ValueKind != JsonValueKind.String || origin.GetString() != SchemaFieldOrigin.Module)
                    .Select(field => field.GetProperty("key").GetString()!)],
                counts[type.Id].Count(row => !row.IsArchived), counts[type.Id].Count(row => row.IsArchived))).ToArray();
            var schemaTypes = all.ToDictionary(type => type.Id);
            var workKeys = spec.Code == CoreRecordTypes.WorkTypeCode
                ? readableTypes.ToDictionary(type => type.Id, type => WorkTypeKeys.Of(type, all, unitTypes)) : [];
            var unitKeys = readableTypes.ToDictionary(type => type.Id,
                type => InventoryUnitKey(spec, type, unitKey, all, schemaTypes, knownUnitTypes, textPrimitives));
            var unitValues = spec == CoreRecordTypes.Unit ? [] : rows
                .GroupBy(row => (workKeys.GetValueOrDefault(row.CompositeTypeId)?.ReadUnitKey(row.Data.RootElement)
                    ?? unitKeys[row.CompositeTypeId]) is { } key ? UnitKind(row.Data.RootElement, key) : "unknown")
                .Select(g => new CoreCatalogUnitValue(g.Key, g.Count(row => !row.IsArchived),
                    g.Count(row => row.IsArchived))).ToArray();
            var incoming = query.IncludeIncomingReferrers
                ? (await DomainObjectReferences.FindReferrersAsync(objects, quality, references,
                    rows.Select(row => row.Id).ToHashSet(), ct)).Count : (int?)null;
            result.Add(new(spec.Code, root.Id, reason ?? problem, members, unitValues,
                rows.Sum(row => CatalogRefs.PlacedIn(row.Data.RootElement).Count), incoming));
        }
        return result;
    }

    private static DocumentType[] DataCheckTypes(ModuleTypeSpec spec, DocumentType root,
        IReadOnlyList<DocumentType> all, DocumentType[] affectedTypes) =>
        spec == CoreRecordTypes.Unit ? CoreDirectories.SystemFamily(all, spec.Code, root.Id).Values.ToArray() : affectedTypes;

    public static HashSet<Guid> ProjectionTypeIds(IEnumerable<ModuleTypeSpec> specs, IReadOnlyList<DocumentType> all)
    {
        var ids = new HashSet<Guid>();
        foreach (var spec in specs)
        {
            if (!TypeOwner.IsCore(spec.Module)) continue;
            if (Locate(spec, all).Root is { } root)
                ids.UnionWith(DataCheckTypes(spec, root, all, Family(root, all)).Select(type => type.Id));
        }
        return ids;
    }

    public static void EnsureLockedProjectionTypes(IEnumerable<ModuleTypeSpec> specs,
        IReadOnlyList<DocumentType> all, IReadOnlySet<Guid> locked)
    {
        if (!ProjectionTypeIds(specs, all).IsSubsetOf(locked))
            throw new ConflictException("Состав справочников изменился во время подготовки проекции. Повторите операцию.");
    }

    private static string? VisibilityProblem(DocumentType[] dataTypes) =>
        dataTypes.Any(type => type.Visibility != TypeVisibility.Shared) ? IncompleteFamily : null;

    private static (DocumentType? Root, string? Reason) Locate(ModuleTypeSpec spec, IReadOnlyList<DocumentType> all)
    {
        if (spec == CoreRecordTypes.Nomenclature)
        {
            var role = RoleResolution.Role(FunctionalTag.RoleNomenclature, all);
            if (role.Root is { } bearer) return (bearer, null);
            if (role.Bearers.Count > 0) return (null, "Роль номенклатуры не определяет один справочник.");
        }

        var (root, ambiguous) = CoreDirectories.IsSystemDirectory(spec.Code)
            ? CoreDirectories.Root(all, spec.Code)
            : CoreDirectories.ChooseRoot(all, spec.Code, type => type.Code);
        if (root is null && !ambiguous && spec.Code is CoreRecordTypes.WorkTypeCode or CoreRecordTypes.WorkVariantCode)
            (root, ambiguous) = CoreDirectories.ChooseRoot(all, spec.Code, type => type.Code);
        if (ambiguous)
            return (null, $"Нет однозначного корня «{spec.Code}»: найдены варианты кода в разных регистрах.");
        if (root is null && spec.Code == CoreRecordTypes.UnitCode && all.Any(type => Same(type.Code, spec.Code)))
            return (null, "Тип с кодом единиц измерения не подходит для системного справочника.");
        if (root is null && all.FirstOrDefault(type => Same(type.Name, spec.Name)) is { } namesake)
            return (null, $"Имя справочника занято определением с кодом «{namesake.Code}».");
        return (root, null);
    }

    private (JsonDocument? Schema, string? UnitKey, string? Reason) Plan(
        ModuleTypeSpec spec, DocumentType root, IReadOnlyList<DocumentType> all, IReadOnlyList<DocumentType> family,
        IReadOnlySet<Guid> textPrimitives,
        (IReadOnlyList<DocumentType> Types, DocumentType? Root, bool Ambiguous)? previewUnits = null)
    {
        if (!RoleResolution.IsDirectory(root) || root.Visibility != TypeVisibility.Shared)
            return (null, null, $"Тип «{root.Code}» не является действующим общим справочником.");
        // Модульные скелеты не передаём ядру. Старые пользовательские типы модуля ИД хранятся в общей таблице.
        if (!TypeOwner.IsCore(root.Module)
            && (!Same(root.Module, "id") || root.EditLevel != SchemaEditLevel.Open))
            return (null, null, $"Тип «{root.Code}» принадлежит модулю «{root.Module}».");
        if (JsonNode.Parse(root.Schema.RootElement.GetRawText()) is not JsonObject schema
            || schema[FieldsProperty] is { } member && member is not JsonArray)
            return (null, null, $"Определение «{root.Code}» не содержит корректную схему полей.");

        var targetCode = TargetCode(spec);
        var unitTargets = targetCode == CoreRecordTypes.UnitCode ? previewUnits : null;
        var targetTypes = unitTargets?.Types ?? all;
        var (target, ambiguousTarget) = unitTargets is { } units
            ? (units.Root, units.Ambiguous) : CoreDirectories.Root(all, targetCode);
        var byId = all.ToDictionary(type => type.Id);
        var targetFamily = CoreDirectories.ReferenceFamily(targetTypes, targetCode)?.Keys.ToHashSet() ?? [];
        var effective = DocumentTypeSchemaReader.EffectiveFields(root.Id, byId);
        var tagged = SchemaTags.TaggedFieldsInSchemaOrder(root, all);
        var local = LocalFields(root.Schema.RootElement).GroupBy(field => field.GetProperty("key").GetString()!).ToArray();
        if (local.Any(group => group.Skip(1).Any()))
            return (null, null, $"Определение «{root.Code}» содержит повторяющиеся ключи полей.");
        var fields = local.ToDictionary(group => group.Key, group => group.Single());
        var projectedFields = schema[FieldsProperty] as JsonArray ?? [];
        if (schema[FieldsProperty] is null) schema[FieldsProperty] = projectedFields;
        var claimed = new HashSet<string>();
        string? unitKey = null;
        var workIdentity = spec.Code == CoreRecordTypes.WorkTypeCode
            ? SchemaTags.OrderedKeysWithTag(root, all, FunctionalTag.Identity) : [];
        if (workIdentity.Count == 1)
            return (null, null, "У вида работы найден только один компонент ключа. Нужно сопоставить код и наименование.");
        foreach (var declared in spec.Fields)
        {
            var workKey = spec.Code == CoreRecordTypes.WorkTypeCode ? declared.Key switch
            {
                "Код" => workIdentity.ElementAtOrDefault(0),
                CoreRecordTypes.NameField => workIdentity.ElementAtOrDefault(1),
                _ => null,
            } : null;
            var fallbackName = declared.Key == CoreRecordTypes.NameField
                && spec.Code is not (CoreRecordTypes.WorkTypeCode or CoreRecordTypes.WorkVariantCode)
                && !effective.Any(field => field.Key == declared.Key)
                ? tagged.Where(tag => tag.Tag.Code == FunctionalTag.Identity).Select(tag => tag.Key)
                    .Distinct().Take(2).ToArray() : [];
            var candidates = effective.Where(field => field.Key == declared.Key || field.Key == workKey
                || fallbackName.Length == 1 && field.Key == fallbackName[0]
                || tagged.Any(tag => tag.Key == field.Key && declared.Tags.Contains(tag.Tag.Code)
                    && tag.Tag.Code != FunctionalTag.Identity)
                || declared.Target == CoreRecordTypes.UnitCode && field.TypeId is { } id && targetFamily.Contains(id))
                .ToArray();
            if (candidates.Length == 0 && declared.Tags.Contains(FunctionalTag.NomenclatureArticle))
                candidates = effective.Where(field => !claimed.Contains(field.Key)
                    && (field.Required || tagged.Any(tag => tag.Key == field.Key && tag.Tag.Code == FunctionalTag.Identity))
                    && LooksLikeArticle(field)).ToArray();
            if (candidates.Length > 1 && declared.Target == CoreRecordTypes.UnitCode)
            {
                var defined = candidates.Where(field => fields.TryGetValue(field.Key, out var localField)
                    && localField.TryGetProperty(SchemaFieldOrigin.Property, out var origin)
                    && origin.ValueKind == JsonValueKind.String && origin.GetString() == SchemaFieldOrigin.Module).ToArray();
                if (defined.Length == 1) candidates = defined;
            }
            if (candidates.Length > 1)
                return (null, unitKey, $"Назначению «{declared.Title}» соответствует несколько полей.");

            var existing = candidates.SingleOrDefault();
            var key = existing?.Key ?? declared.Key;
            if (declared.Target is not null) unitKey = key;
            if (!claimed.Add(key) || existing is not null && !fields.ContainsKey(key))
                return (null, unitKey, $"Поле «{key}» унаследовано или используется в нескольких назначениях.");
            if (declared.Target is not null && existing is null && target is null)
                return (null, unitKey, MissingTargetProblem(spec, ambiguousTarget));
            if (declared.Target == CoreRecordTypes.UnitCode && existing?.Type is CoreRecordTypes.StringFieldType or "text" or "primitive")
                return (null, unitKey, $"Поле «{key}» хранит текстовые единицы. Требуется сверка со справочником.");
            if (existing is not null && (existing.Computed || !Compatible(existing, declared, targetFamily)))
                return (null, unitKey, $"Поле «{key}» имеет несовместимый вид или цель ссылки.");

            if (spec == CoreRecordTypes.Nomenclature
                && !tagged.Any(tag => tag.Key == key && declared.Tags.Contains(tag.Tag.Code))
                && LegacyNomenclatureFieldProblem(family, all, byId, declared, key, textPrimitives,
                    addingField: existing is null) is { } legacy)
                return (null, unitKey, legacy);

            var old = fields.GetValueOrDefault(key);
            var node = old.ValueKind == JsonValueKind.Object ? JsonNode.Parse(old.GetRawText())!.AsObject() : null;
            var oldTags = (node?["tags"] as JsonArray ?? [])
                .OfType<JsonValue>().Select(tag => tag.TryGetValue<string>(out var value) ? value : null)
                .OfType<string>().ToArray();
            var system = declared with
            {
                Key = key,
                Type = existing?.Type ?? declared.Type,
                Required = declared.Required || existing?.Required == true,
                Tags = [.. oldTags.Concat(declared.Tags.Where(tag => !oldTags.Any(oldTag =>
                    TagCode.CodeOf(tag) == TagCode.CodeOf(oldTag)))).Distinct()],
            };
            var targets = declared.Target is not null
                ? new Dictionary<string, Guid> { [key] = existing?.TypeId ?? target!.Id } : [];
            var updated = ModuleTypeProjectionHandler.Field(system, node, targets);
            if (existing?.Title is { } title) updated["title"] = title;
            var index = -1;
            for (var i = 0; i < projectedFields.Count; i++)
                if (projectedFields[i] is JsonObject entry && entry["key"] is JsonValue entryKey
                    && entryKey.TryGetValue<string>(out var value) && value == key) { index = i; break; }
            if (index >= 0) projectedFields[index] = updated; else projectedFields.Add(updated);
        }

        if (spec.TypeTags is { } typeTags)
        {
            var oldTags = schema["tags"] as JsonArray ?? [];
            if (schema["tags"] is not JsonArray) schema["tags"] = oldTags;
            foreach (var tag in typeTags.Where(tag => !SchemaTags.SchemaHasTypeTag(root.Schema, tag)))
                oldTags.Add(tag);
        }

        var draft = JsonDocument.Parse(schema.ToJsonString());
        var projected = root.WithSchema(draft);
        projected.SetOwner(TypeOwner.Core);
        byId[root.Id] = projected;
        if (ChangedLookupKey(family, all, byId) is { } changedKey)
        {
            var catalog = spec == CoreRecordTypes.Nomenclature ? "номенклатуры" : $"справочника «{spec.Name}»";
            return Reject($"Проекция изменила бы действующий ключ поиска {catalog} у типа «{changedKey}». Требуется предварительная сверка.");
        }
        var conflicts = TagCardinalityValidator.Validate(tags, projected, all).Select(v => v.Describe())
            .Concat(RoleResolution.OverlapProblems(tags, projected, all))
            .Concat(TypeOwnershipRules.Violations(projected, byId)).ToArray();
        if (conflicts.Length > 0) return Reject(string.Join(" ", conflicts));

        foreach (var child in family.Where(type => type.Id != root.Id))
        {
            var own = LocalFields(child.Schema.RootElement).Any(field => claimed.Contains(field.GetProperty("key").GetString()!));
            var effectiveKeys = DocumentTypeSchemaReader.EffectiveFields(child.Id, byId).Select(field => field.Key).ToHashSet();
            if (own || !claimed.IsSubsetOf(effectiveKeys))
                return Reject($"Подтип «{child.Code}» переопределяет или скрывает системное поле.");
        }
        return (draft, unitKey, null);

        (JsonDocument?, string?, string?) Reject(string reason)
        {
            draft.Dispose();
            return (null, unitKey, reason);
        }
    }

    private static string? ChangedLookupKey(IReadOnlyList<DocumentType> family, IReadOnlyList<DocumentType> all,
        IReadOnlyDictionary<Guid, DocumentType> byId)
    {
        var proposed = byId.Values.ToArray();
        foreach (var type in family)
        {
            var key = SchemaTags.OrderedKeysWithTag(type, all, FunctionalTag.Identity);
            if (key.Count > 0 && !key.SequenceEqual(SchemaTags.OrderedKeysWithTag(byId[type.Id], proposed, FunctionalTag.Identity)))
                return type.Name;
        }
        return null;
    }

    private static string? InventoryUnitKey(ModuleTypeSpec spec, DocumentType type, string? plannedKey,
        IReadOnlyList<DocumentType> all, IReadOnlyDictionary<Guid, DocumentType> byId, IReadOnlySet<Guid> knownUnitTypes,
        IReadOnlySet<Guid> textPrimitives)
    {
        if (CoreDirectories.TaggedKey(type, all, FunctionalTag.NomenclatureUnit) is { } tagged) return tagged;
        var fields = DocumentTypeSchemaReader.EffectiveFields(type.Id, byId);
        if (spec == CoreRecordTypes.Nomenclature && !type.IsAbstract)
        {
            var intake = NomenclatureIntakeLayout.Describe(type, byId);
            // Сводка читает действующее поле даже у справочника, проекция которого отложена.
            var choices = LegacyTextUnits(fields, textPrimitives).Select(field => field.Key);
            if (intake.Refusals.Count == 0)
                choices = choices.Concat(intake.Fields.Where(field => IsLegacyUnitReference(field, knownUnitTypes))
                    .Select(field => field.Key));
            var known = choices.Take(2).ToArray();
            if (known.Length > 0) return known.Length == 1 ? known[0] : null;
        }
        return (fields.FirstOrDefault(field => field.Key == plannedKey)
            ?? fields.FirstOrDefault(field => field.Key == CoreRecordTypes.UnitCode))?.Key;
    }

    private static string? LegacyNomenclatureFieldProblem(IReadOnlyList<DocumentType> family,
        IReadOnlyList<DocumentType> all, IReadOnlyDictionary<Guid, DocumentType> byId, ModuleFieldSpec declared, string key,
        IReadOnlySet<Guid> textPrimitives, bool addingField)
    {
        var article = declared.Tags.Contains(FunctionalTag.NomenclatureArticle);
        var unit = declared.Tags.Contains(FunctionalTag.NomenclatureUnit);
        if (!article && !unit) return null;
        var knownUnitTypes = unit ? CoreDirectories.KnownUnitTypes(all) : [];
        foreach (var type in family)
        {
            var mapped = unit ? CoreDirectories.TaggedKey(type, all, FunctionalTag.NomenclatureUnit) : null;
            if (unit && LegacyTextUnits(DocumentTypeSchemaReader.EffectiveFields(type.Id, byId), textPrimitives, mapped)
                    .FirstOrDefault() is { } text)
                return $"Поле «{text.Key}» у типа «{type.Name}» хранит текстовые единицы. Требуется сверка со справочником.";
            if (type.IsAbstract) continue;
            var intake = NomenclatureIntakeLayout.Describe(type, byId);
            if (intake.Refusals.Count > 0) continue;
            if (article)
            {
                // Короткая форма берёт первый подходящий артикул среди своих полей, кроме поля названия.
                // Необязательные компоненты identity тоже входят в эту форму.
                var name = intake.Fields.FirstOrDefault(field => field.Identity && field.TargetTypeId is null);
                var legacy = intake.Fields.FirstOrDefault(field => field.TargetTypeId is null && field != name
                    && CoreDirectories.IsLegacyArticleField(field.Key, field.Title));
                if (legacy is not null && legacy.Key != key) return MappingProblem(type.Name, legacy.Title);
            }
            else
            {
                // Учитываем прежнюю единицу из короткой формы и отдельные справочники поставщиков.
                var choices = intake.Fields.Where(field => field.Key != key && field.TargetTypeId is not null).ToArray();
                var legacy = choices.FirstOrDefault(field => mapped is null
                    ? IsLegacyUnitReference(field, knownUnitTypes) : field.Key == mapped);
                if (legacy is not null) return MappingProblem(type.Name, legacy.Title);
                // Без назначенного поля форма ищет единицу по вариантам всех полей выбора.
                // Тэг меняет подстановку и при принятии существующего поля. Явное поле производителя
                // не мешает принять уже объявленную системную единицу.
                if (mapped is null && choices.Any(field => addingField
                    || !field.Key.Equals("Производитель", StringComparison.OrdinalIgnoreCase)))
                    return $"Проверьте назначение единицы у типа «{type.Name}»: в короткой форме уже есть поля выбора.";
            }
        }
        return null;

        string MappingProblem(string type, string field) =>
            $"Сопоставьте поле «{field}» у типа «{type}» с назначением «{declared.Title}».";
    }

    private async Task<HashSet<Guid>> ReadTextPrimitivesAsync(CancellationToken ct) =>
        (await primitives.FindAsync(primitive => primitive.BaseType == CoreRecordTypes.StringFieldType, ct))
        .Select(primitive => primitive.Id).ToHashSet();

    private static IEnumerable<SchemaFieldInfo> LegacyTextUnits(IReadOnlyList<SchemaFieldInfo> fields,
        IReadOnlySet<Guid> textPrimitives, string? mapped = null) =>
        fields.Where(field => !field.Computed && (field.Type is CoreRecordTypes.StringFieldType or "text"
                || field.Type == "primitive" && field.TypeId is { } id && textPrimitives.Contains(id))
            && (mapped is not null ? field.Key == mapped
                : CoreDirectories.IsLegacyUnitIdentityName(field.Key) || CoreDirectories.IsLegacyUnitIdentityName(field.Title)));

    private static bool IsLegacyUnitReference(IntakeField field, IReadOnlySet<Guid> knownUnitTypes) =>
        field.TargetTypeId is { } target && (knownUnitTypes.Contains(target)
            || CoreDirectories.IsUnitFieldName(field.Key) || CoreDirectories.IsUnitFieldName(field.Title));

    private static bool LooksLikeArticle(SchemaFieldInfo field) => field.Type is CoreRecordTypes.StringFieldType or "text"
        && !field.Locked && !field.Computed && CoreDirectories.IsLegacyArticleField(field.Key, field.Title);

    private async Task<string?> CheckDataAsync(ModuleTypeSpec spec, DocumentType root, JsonDocument draft, string? referenceKey,
        IReadOnlyList<DocumentType> all, IReadOnlyList<DomainObject> rows, bool hasLinks, CancellationToken ct)
    {
        if (hasLinks && await HasQualityLinkRiskAsync(mediator, root.Id, draft, ct))
            return "Проекция изменила бы ключ подбора документов качества. Нужна предварительная сверка.";

        if (spec == CoreRecordTypes.Unit) return null;
        var variant = spec.Code == CoreRecordTypes.WorkVariantCode;
        var targetCode = TargetCode(spec);
        var targets = CoreDirectories.ReferenceFamily(all, targetCode);
        if (targets is null) return TargetProblem(spec, all);
        var after = all.ToDictionary(type => type.Id);
        after[root.Id] = root.WithSchema(draft);
        var referenceField = DocumentTypeSchemaReader.EffectiveFields(root.Id, after)
            .FirstOrDefault(field => field.Key == referenceKey && (variant || field.ReferenceOnly)
                && field.TypeId is { } target && targets.ContainsKey(target));
        if (referenceField is null)
            return variant ? "Поле ссылки на вид работы не найдено." : "Поле системной единицы не найдено.";
        if (spec.Code == CoreRecordTypes.WorkTypeCode)
        {
            var workFamily = CoreDirectories.ReferenceFamily(all, spec.Code)
                ?? CoreDirectories.SystemFamily(all, spec.Code, root.Id);
            var workRows = rows.Where(row => workFamily.ContainsKey(row.CompositeTypeId)).ToArray();
            var unitTypes = targets.Keys.ToHashSet();
            var previous = workRows.Select(row => row.CompositeTypeId).Distinct()
                .ToDictionary(id => id, id => WorkTypeKeys.Of(workFamily[id], all, unitTypes));
            if (workRows.Any(row => CoreDirectories.Reference(row.Data.RootElement,
                previous[row.CompositeTypeId].ReadUnitKey(row.Data.RootElement)) is { } old
                && old != CoreDirectories.Reference(row.Data.RootElement, referenceField.Key)))
                return "Проекция изменила бы действующую единицу вида работы. Требуется предварительная сверка.";
        }
        if (variant && rows.Any(row => string.IsNullOrWhiteSpace(
                CoreDirectories.Text(row.Data.RootElement, CoreRecordTypes.WorkVariantNameKey))))
            return "Есть варианты работ без наименования. Требуется предварительная сверка.";

        var ids = rows.Select(row => CoreDirectories.Reference(row.Data.RootElement, referenceField.Key))
            .OfType<Guid>().Distinct().ToArray();
        var targetIds = CoreDirectories.SystemFamily(all, targetCode, referenceField.TypeId!.Value).Keys.ToArray();
        var valid = (await objects.FindAsync(row => ids.Contains(row.Id) && targetIds.Contains(row.CompositeTypeId)
            && (variant || row.ScopeLevel == CatalogScope.System) && row.Facet == null, ct)).Select(row => row.Id).ToHashSet();
        var invalid = rows.Count(row => UnitKind(row.Data.RootElement, referenceField.Key) switch
        {
            "empty" => referenceField.Required,
            "reference" => !valid.Contains(CoreDirectories.Reference(row.Data.RootElement, referenceField.Key)!.Value),
            _ => true,
        });
        var targetName = variant ? "вид работы" : "единицу";
        return invalid == 0 ? null : $"Поле «{referenceField.Key}»: карточек без допустимой ссылки на {targetName} — {invalid}.";
    }

    internal static async ValueTask<bool> HasQualityLinkRiskAsync(IMediator mediator, Guid typeId, JsonDocument draft,
        CancellationToken ct) =>
        (await mediator.Send(new MaterialIdentityImpactQuery(typeId, draft), ct)) is
            { AffectedLinks: > 0 } or { UnverifiedLinks: > 0 };

    private static bool Compatible(SchemaFieldInfo current, ModuleFieldSpec declared, IReadOnlySet<Guid> units) =>
        declared.Target is not null ? current.Type == declared.Type && current.TypeId is { } target && units.Contains(target)
            : current.Type == declared.Type || declared.Type == CoreRecordTypes.StringFieldType && current.Type == "text";

    private static string UnitKind(JsonElement data, string? key) =>
        key is null || data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(key, out var value)
            || value.ValueKind == JsonValueKind.Null || value.ValueKind == JsonValueKind.String
                && string.IsNullOrWhiteSpace(value.GetString()) ? "empty"
        : CatalogRefs.EntryId(value) is not null ? "reference"
        : value.ValueKind == JsonValueKind.String ? "text" : "unsupported";

    private static bool Same(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static string TargetCode(ModuleTypeSpec spec) =>
        spec.Code == CoreRecordTypes.WorkVariantCode ? CoreRecordTypes.WorkTypeCode : CoreRecordTypes.UnitCode;

    private static string? TargetProblem(ModuleTypeSpec spec, IReadOnlyList<DocumentType> all)
    {
        var (root, ambiguous) = CoreDirectories.Root(all, TargetCode(spec));
        return root is null ? MissingTargetProblem(spec, ambiguous) : null;
    }

    private static string? MissingTargetProblem(ModuleTypeSpec spec, bool ambiguous)
    {
        if (spec == CoreRecordTypes.Unit) return null;
        if (spec.Code == CoreRecordTypes.WorkVariantCode)
            return ambiguous ? "Нет однозначного корня справочника видов работ." : "Системный справочник видов работ ещё не готов.";
        return ambiguous ? "Нет однозначного корня справочника единиц измерения."
            : "Системный справочник единиц ещё не готов.";
    }

    private static DocumentType[] Family(DocumentType root, IReadOnlyList<DocumentType> all)
    {
        var byId = all.ToDictionary(type => type.Id);
        return all.Where(type => DocumentTypeSchemaReader.IsSameOrDescendant(type.Id, root.Id, byId)).ToArray();
    }

    private Task<IReadOnlyList<DomainObject>> ReadRowsAsync(DocumentType[] family, CancellationToken ct)
    {
        var ids = family.Select(type => type.Id).ToArray();
        return objects.FindAsync(row => ids.Contains(row.CompositeTypeId) && row.Facet == null, ct);
    }

    private static IEnumerable<JsonElement> LocalFields(JsonElement schema) =>
        schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty(FieldsProperty, out var fields)
            && fields.ValueKind == JsonValueKind.Array
            ? fields.EnumerateArray().Where(field => field.ValueKind == JsonValueKind.Object
                && field.TryGetProperty("key", out var key) && key.ValueKind == JsonValueKind.String)
            : [];

}
