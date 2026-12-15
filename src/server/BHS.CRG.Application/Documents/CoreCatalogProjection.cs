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

/// <summary>Проекция справочников, которые могли существовать до объявления ядром.</summary>
public sealed record ProjectCoreCatalogCommand(ModuleTypeSpec Spec) : IRequest<CoreCatalogProjectionResult>;

public sealed record CoreCatalogProjectionResult(bool NeedsCreation, string? Reason = null);

public sealed record CoreCatalogInventoryQuery(bool IncludeIncomingReferrers = false)
    : IRequest<IReadOnlyList<CoreCatalogInventory>>;

public sealed record CoreCatalogInventory(
    string Catalog, Guid? RootId, string? Reason, IReadOnlyList<CoreCatalogFamilyMember> Types,
    IReadOnlyList<CoreCatalogUnitValue> Units, int OutgoingReferences, int? IncomingReferrers);

public sealed record CoreCatalogFamilyMember(Guid Id, string Name, DateTimeOffset SchemaVersion,
    IReadOnlyList<string> ExtensionFields, int Active, int Archived);

public sealed record CoreCatalogUnitValue(string Kind, int Active, int Archived);

public sealed class CoreCatalogProjectionHandler(
    IRepository<DocumentType> types,
    IRepository<PrimitiveType> primitives,
    IRepository<DomainObject> objects,
    IRepository<QualityDocument> quality,
    IRepository<MaterialQualityLink> links,
    IReferenceIndex references,
    TagCatalog tags,
    IMediator mediator)
    : IRequestHandler<ProjectCoreCatalogCommand, CoreCatalogProjectionResult>,
      IRequestHandler<CoreCatalogInventoryQuery, IReadOnlyList<CoreCatalogInventory>>
{
    public static bool Handles(ModuleTypeSpec spec) => spec == CoreRecordTypes.Unit
        || spec == CoreRecordTypes.Nomenclature || spec == CoreRecordTypes.WorkType || spec == CoreRecordTypes.WorkVariant;

    public async ValueTask<CoreCatalogProjectionResult> Handle(ProjectCoreCatalogCommand command, CancellationToken ct)
    {
        var all = await types.GetAllAsync(ct);
        var (root, reason) = Locate(command.Spec, all);
        if (reason is not null) return new(false, reason);
        if (TargetProblem(command.Spec, all) is { } targetProblem) return new(false, targetProblem);
        if (root is null) return new(true);

        var textPrimitives = command.Spec == CoreRecordTypes.Nomenclature ? await ReadTextPrimitivesAsync(ct) : [];
        var (draft, unitKey, problem) = Plan(command.Spec, root, all, textPrimitives);
        if (problem is not null || draft is null) return new(false, problem);
        var unchanged = JsonElement.DeepEquals(root.Schema.RootElement, draft.RootElement);
        if (unchanged && TypeOwner.IsCore(root.Module) && root.EditLevel == command.Spec.Level)
            return new(false);

        var family = Family(root, all);
        var rows = await ReadRowsAsync(family, ct);
        problem = await CheckDataAsync(command.Spec, root, draft, unitKey, all, rows, ct);
        if (problem is not null) return new(false, problem);

        root.UpdateSchema(draft);
        root.SetOwner(TypeOwner.Core);
        root.SetLevel(command.Spec.Level);
        types.Update(root);
        await types.SaveChangesAsync(ct);
        return new(false);
    }

    public async ValueTask<IReadOnlyList<CoreCatalogInventory>> Handle(CoreCatalogInventoryQuery query, CancellationToken ct)
    {
        var all = await types.GetAllAsync(ct);
        var result = new List<CoreCatalogInventory>();
        var unitTypes = CoreDirectories.Family(all, CoreRecordTypes.UnitCode)?.Keys.ToHashSet() ?? [];
        var knownUnitTypes = CoreDirectories.KnownUnitTypes(all);
        var textPrimitives = await ReadTextPrimitivesAsync(ct);
        foreach (var spec in CoreRecordTypes.All.Where(spec => Handles(spec) && spec != CoreRecordTypes.WorkVariant))
        {
            var (root, reason) = Locate(spec, all);
            if (root is null)
            {
                reason ??= TargetProblem(spec, all);
                result.Add(new(spec.Code, null, reason, [], [], 0, query.IncludeIncomingReferrers ? 0 : null));
                continue;
            }

            var family = Family(root, all);
            var readableFamily = root.Visibility == TypeVisibility.Shared
                ? family.Where(type => type.Visibility == TypeVisibility.Shared).ToArray() : [];
            var rows = await ReadRowsAsync(readableFamily, ct);
            var (draft, unitKey, problem) = Plan(spec, root, all, textPrimitives);
            if (family.Length != readableFamily.Length)
                problem ??= "Доступна только часть семейства. Полная предварительная проверка требует доступа ко всем его типам.";
            else if (reason is null && problem is null && draft is not null)
                problem = await CheckDataAsync(spec, root, draft, unitKey, all, rows, ct);

            var counts = rows.ToLookup(row => row.CompositeTypeId);
            var members = readableFamily.Select(type => new CoreCatalogFamilyMember(type.Id, type.Name, type.UpdatedAt,
                [.. LocalFields(type.Schema.RootElement).Where(field =>
                        !field.TryGetProperty(SchemaFieldOrigin.Property, out var origin)
                        || origin.ValueKind != JsonValueKind.String || origin.GetString() != SchemaFieldOrigin.Module)
                    .Select(field => field.GetProperty("key").GetString()!)],
                counts[type.Id].Count(row => !row.IsArchived), counts[type.Id].Count(row => row.IsArchived))).ToArray();
            var schemaTypes = all.ToDictionary(type => type.Id);
            var workKeys = spec == CoreRecordTypes.WorkType
                ? readableFamily.ToDictionary(type => type.Id, type => WorkTypeKeys.Of(type, all, unitTypes)) : [];
            var unitKeys = readableFamily.ToDictionary(type => type.Id,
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

    private static (DocumentType? Root, string? Reason) Locate(ModuleTypeSpec spec, IReadOnlyList<DocumentType> all)
    {
        if (spec == CoreRecordTypes.Nomenclature)
        {
            var role = RoleResolution.Role(FunctionalTag.RoleNomenclature, all);
            if (role.Root is { } bearer) return (bearer, null);
            if (role.Bearers.Count > 0) return (null, "Роль номенклатуры не определяет один справочник.");
        }

        var root = all.FirstOrDefault(type => Same(type.Code, spec.Code));
        if (root is null && all.FirstOrDefault(type => Same(type.Name, spec.Name)) is { } namesake)
            return (null, $"Имя справочника занято определением с кодом «{namesake.Code}».");
        return (root, null);
    }

    private (JsonDocument? Schema, string? UnitKey, string? Reason) Plan(
        ModuleTypeSpec spec, DocumentType root, IReadOnlyList<DocumentType> all, IReadOnlySet<Guid> textPrimitives)
    {
        if (!RoleResolution.IsDirectory(root) || root.Visibility != TypeVisibility.Shared)
            return (null, null, $"Тип «{root.Code}» не является действующим общим справочником.");
        // Модульные скелеты не передаём ядру. Старые пользовательские типы модуля ИД хранятся в общей таблице.
        if (!TypeOwner.IsCore(root.Module)
            && (!Same(root.Module, "id") || root.EditLevel != SchemaEditLevel.Open))
            return (null, null, $"Тип «{root.Code}» принадлежит модулю «{root.Module}».");
        if (JsonNode.Parse(root.Schema.RootElement.GetRawText()) is not JsonObject schema
            || schema["fields"] is { } member && member is not JsonArray)
            return (null, null, $"Определение «{root.Code}» не содержит корректную схему полей.");

        var target = TargetCatalog(spec, all);
        var byId = all.ToDictionary(type => type.Id);
        var targetFamily = target is null ? [] : Family(target, all).Select(type => type.Id).ToHashSet();
        var family = Family(root, all);
        var effective = DocumentTypeSchemaReader.EffectiveFields(root.Id, byId);
        var tagged = SchemaTags.TaggedFieldsInSchemaOrder(root, all);
        var local = LocalFields(root.Schema.RootElement).GroupBy(field => field.GetProperty("key").GetString()!).ToArray();
        if (local.Any(group => group.Skip(1).Any()))
            return (null, null, $"Определение «{root.Code}» содержит повторяющиеся ключи полей.");
        var fields = local.ToDictionary(group => group.Key, group => group.Single());
        var projectedFields = schema["fields"] as JsonArray ?? [];
        if (schema["fields"] is null) schema["fields"] = projectedFields;
        var claimed = new HashSet<string>();
        string? unitKey = null;
        var workIdentity = spec == CoreRecordTypes.WorkType
            ? SchemaTags.OrderedKeysWithTag(root, all, FunctionalTag.Identity) : [];
        if (workIdentity.Count == 1)
            return (null, null, "У вида работы найден только один компонент ключа. Нужно сопоставить код и наименование.");
        foreach (var declared in spec.Fields)
        {
            var workKey = spec == CoreRecordTypes.WorkType ? declared.Key switch
            {
                "Код" => workIdentity.ElementAtOrDefault(0),
                "Наименование" => workIdentity.ElementAtOrDefault(1),
                _ => null,
            } : null;
            var fallbackName = declared.Key == "Наименование" && spec != CoreRecordTypes.WorkType && spec != CoreRecordTypes.WorkVariant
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
            if (declared.Target is not null && target is null)
                return (null, unitKey, TargetProblem(spec, all));
            if (declared.Target == CoreRecordTypes.UnitCode && existing?.Type is "string" or "text" or "primitive")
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
            var targets = declared.Target is not null && target is not null
                ? new Dictionary<string, Guid> { [key] = existing?.TypeId ?? target.Id } : [];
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
            return (null, unitKey, $"Проекция изменила бы действующий ключ поиска {catalog} у типа «{changedKey}». Требуется предварительная сверка.");
        }
        var conflicts = TagCardinalityValidator.Validate(tags, projected, all).Select(v => v.Describe())
            .Concat(RoleResolution.OverlapProblems(tags, projected, all))
            .Concat(TypeOwnershipRules.Violations(projected, byId)).ToArray();
        if (conflicts.Length > 0) return (null, unitKey, string.Join(" ", conflicts));

        foreach (var child in family.Where(type => type.Id != root.Id))
        {
            var own = LocalFields(child.Schema.RootElement).Any(field => claimed.Contains(field.GetProperty("key").GetString()!));
            var effectiveKeys = DocumentTypeSchemaReader.EffectiveFields(child.Id, byId).Select(field => field.Key).ToHashSet();
            if (own || !claimed.IsSubsetOf(effectiveKeys))
                return (null, unitKey, $"Подтип «{child.Code}» переопределяет или скрывает системное поле.");
        }
        return (draft, unitKey, null);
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
                    && LooksLikeArticle(field.Key, field.Title));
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
        (await primitives.FindAsync(primitive => primitive.BaseType == "string", ct)).Select(primitive => primitive.Id).ToHashSet();

    private static IEnumerable<SchemaFieldInfo> LegacyTextUnits(IReadOnlyList<SchemaFieldInfo> fields,
        IReadOnlySet<Guid> textPrimitives, string? mapped = null) =>
        fields.Where(field => !field.Computed && (field.Type is "string" or "text"
                || field.Type == "primitive" && field.TypeId is { } id && textPrimitives.Contains(id))
            && (mapped is not null ? field.Key == mapped
                : CoreDirectories.IsLegacyUnitIdentityName(field.Key) || CoreDirectories.IsLegacyUnitIdentityName(field.Title)));

    private static bool IsLegacyUnitReference(IntakeField field, IReadOnlySet<Guid> knownUnitTypes) =>
        field.TargetTypeId is { } target && (knownUnitTypes.Contains(target)
            || CoreDirectories.IsUnitFieldName(field.Key) || CoreDirectories.IsUnitFieldName(field.Title));

    private static bool LooksLikeArticle(SchemaFieldInfo field) => field.Type is "string" or "text"
        && !field.Locked && !field.Computed && LooksLikeArticle(field.Key, field.Title);

    private static bool LooksLikeArticle(string key, string? title) => key.Contains("артикул", StringComparison.OrdinalIgnoreCase)
        || title?.Contains("артикул", StringComparison.OrdinalIgnoreCase) == true;

    private async Task<string?> CheckDataAsync(ModuleTypeSpec spec, DocumentType root, JsonDocument draft, string? unitKey,
        IReadOnlyList<DocumentType> all, IReadOnlyList<DomainObject> rows, CancellationToken ct)
    {
        var projected = root.WithSchema(draft);
        var after = all.Select(type => type.Id == root.Id ? projected : type).ToArray();
        var oldSchema = new MaterialKeySchema(all);
        var newSchema = new MaterialKeySchema(after);
        var matchingChanged = !MaterialIdentity.KeysOf(all).SequenceEqual(MaterialIdentity.KeysOf(after))
            || !oldSchema.SameReferenceMatching(newSchema);
        var lookupChanged = !SchemaTags.OrderedKeysWithTag(root, all, FunctionalTag.Identity)
            .SequenceEqual(SchemaTags.OrderedKeysWithTag(projected, after, FunctionalTag.Identity));
        if ((matchingChanged || lookupChanged || oldSchema.HasChangedUntypedPaths(newSchema)
                || oldSchema.HasChangedMaterialPaths(newSchema, oldSchema.MaterialContainers(requireReferenceFields: true),
                    newSchema.MaterialContainers(requireReferenceFields: true)))
            && (await links.FindAsync(_ => true, ct)).Count > 0
            && (matchingChanged || (await mediator.Send(new IdentityImpactQuery(root.Id, draft), ct)).AffectedLinks > 0))
            return "Проекция изменила бы ключ подбора документов качества. Нужна предварительная сверка.";

        if (spec == CoreRecordTypes.Unit) return null;
        var workVariant = spec == CoreRecordTypes.WorkVariant;
        var units = CoreDirectories.Family(all, workVariant ? CoreRecordTypes.WorkTypeCode : CoreRecordTypes.UnitCode);
        if (units is null) return TargetProblem(spec, all);
        var unit = DocumentTypeSchemaReader.EffectiveFields(root.Id, after.ToDictionary(type => type.Id))
            .FirstOrDefault(field => field.Key == unitKey && (workVariant || field.ReferenceOnly)
                && field.TypeId is { } target && units.ContainsKey(target));
        if (unit is null) return workVariant ? "Поле ссылки на вид работы не найдено." : "Поле системной единицы не найдено.";
        if (spec == CoreRecordTypes.WorkType)
        {
            var byId = all.ToDictionary(type => type.Id);
            var unitTypes = units.Keys.ToHashSet();
            var previous = rows.Select(row => row.CompositeTypeId).Distinct()
                .ToDictionary(id => id, id => WorkTypeKeys.Of(byId[id], all, unitTypes));
            if (rows.Any(row => CoreDirectories.Reference(row.Data.RootElement,
                previous[row.CompositeTypeId].ReadUnitKey(row.Data.RootElement)) is { } old
                && old != CoreDirectories.Reference(row.Data.RootElement, unit.Key)))
                return "Проекция изменила бы действующую единицу вида работы. Требуется предварительная сверка.";
        }
        if (workVariant && rows.Any(row => string.IsNullOrWhiteSpace(CoreDirectories.Text(row.Data.RootElement,
                CoreRecordTypes.WorkVariantNameKey))))
            return "Есть варианты работ без наименования. Требуется предварительная сверка.";

        var ids = rows.Select(row => CoreDirectories.Reference(row.Data.RootElement, unit.Key))
            .OfType<Guid>().Distinct().ToArray();
        var unitIds = Family(units[unit.TypeId!.Value], all).Select(type => type.Id).ToArray();
        var valid = (await objects.FindAsync(row => ids.Contains(row.Id) && unitIds.Contains(row.CompositeTypeId)
            && row.ScopeLevel == CatalogScope.System && row.Facet == null, ct)).Select(row => row.Id).ToHashSet();
        var invalid = rows.Count(row => UnitKind(row.Data.RootElement, unit.Key) switch
        {
            "empty" => unit.Required,
            "reference" => !valid.Contains(CoreDirectories.Reference(row.Data.RootElement, unit.Key)!.Value),
            _ => true,
        });
        var targetName = workVariant ? "вид работы" : "единицу";
        return invalid == 0 ? null : $"Поле «{unit.Key}»: карточек без допустимой ссылки на {targetName} — {invalid}.";
    }

    private static bool Compatible(SchemaFieldInfo current, ModuleFieldSpec declared, IReadOnlySet<Guid> units) =>
        declared.Target is not null ? current.Type == declared.Type && current.TypeId is { } target && units.Contains(target)
            : current.Type == declared.Type || declared.Type == "string" && current.Type == "text";

    private static string UnitKind(JsonElement data, string? key) =>
        key is null || data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(key, out var value)
            || value.ValueKind == JsonValueKind.Null || value.ValueKind == JsonValueKind.String
                && string.IsNullOrWhiteSpace(value.GetString()) ? "empty"
        : CatalogRefs.EntryId(value) is not null ? "reference"
        : value.ValueKind == JsonValueKind.String ? "text" : "unsupported";

    private static bool Same(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static string? TargetProblem(ModuleTypeSpec spec, IReadOnlyList<DocumentType> all) =>
        spec == CoreRecordTypes.Unit || TargetCatalog(spec, all) is not null ? null : spec == CoreRecordTypes.WorkVariant
            ? "Системный справочник видов работ ещё не готов."
            : "Системный справочник единиц ещё не готов.";

    private static DocumentType? TargetCatalog(ModuleTypeSpec spec, IReadOnlyList<DocumentType> all) =>
        all.FirstOrDefault(type => Same(type.Code, spec == CoreRecordTypes.WorkVariant ? CoreRecordTypes.WorkTypeCode : CoreRecordTypes.UnitCode)
            && RoleResolution.IsDirectory(type) && TypeOwner.IsCore(type.Module)
            && (spec == CoreRecordTypes.WorkVariant || type.EditLevel == SchemaEditLevel.Extendable));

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
        schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty("fields", out var fields)
            && fields.ValueKind == JsonValueKind.Array
            ? fields.EnumerateArray().Where(field => field.ValueKind == JsonValueKind.Object
                && field.TryGetProperty("key", out var key) && key.ValueKind == JsonValueKind.String)
            : [];

    internal static IEnumerable<string> InheritanceProblems(DocumentType saving, IReadOnlyList<DocumentType> all)
    {
        var after = all.Where(type => type.Id != saving.Id).Append(saving).ToArray();
        var byId = after.ToDictionary(type => type.Id);
        foreach (var member in Family(saving, after))
        {
            var own = LocalFields(member.Schema.RootElement)
                .Select(field => field.GetProperty("key").GetString()!).ToHashSet();
            var effective = DocumentTypeSchemaReader.EffectiveFields(member.Id, byId).Select(field => field.Key).ToHashSet();
            var visited = new HashSet<Guid>();
            for (var current = member.ParentId; current is { } id && visited.Add(id) && byId.TryGetValue(id, out var ancestor);
                current = ancestor.ParentId)
            {
                if (!TypeOwner.IsCore(ancestor.Module) || ancestor.EditLevel != SchemaEditLevel.Extendable) continue;
                var declared = LocalFields(ancestor.Schema.RootElement)
                    .Where(field => field.TryGetProperty(SchemaFieldOrigin.Property, out var origin)
                        && origin.ValueKind == JsonValueKind.String && origin.GetString() == SchemaFieldOrigin.Module)
                    .Select(field => field.GetProperty("key").GetString()!).ToArray();
                if (!declared.Contains(CoreRecordTypes.OnecKey)) continue;
                foreach (var key in declared.Where(key => own.Contains(key) || !effective.Contains(key)))
                    yield return $"Подтип «{member.Name}» не может переопределять или исключать системное поле «{key}».";
            }
        }
    }
}
