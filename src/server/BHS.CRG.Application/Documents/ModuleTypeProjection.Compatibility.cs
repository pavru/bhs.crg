using System.Text.Json;
using System.Text.Json.Nodes;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Common;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Schema;

namespace BHS.CRG.Application.Documents;

public sealed partial class ModuleTypeProjectionHandler
{
    /// <summary>Проверяет порядок проекции 3.6.16 на копии определений в памяти.</summary>
    public static IReadOnlyList<(string Code, string Reason)> PreviousCatalogConflicts(
        IReadOnlyList<ModuleTypeSpec> specs, IReadOnlyList<DocumentType> all, TagCatalog tags,
        IReadOnlyList<DocumentType> beforeUpdate)
    {
        var catalog = all.ToList();
        var originals = beforeUpdate.ToDictionary(type => type.Id);
        var schemas = new List<JsonDocument>();
        var conflicts = new List<(string, string)>();
        try
        {
            foreach (var spec in specs)
            {
                try
                {
                    if (ProjectPreviousCatalog(spec, catalog, tags, schemas) is not { } projected) continue;
                    if (PreviousRemovedFieldsConflict(originals.GetValueOrDefault(projected.Id), projected) is { } removed)
                        conflicts.Add((spec.Code, removed));

                    var index = catalog.FindIndex(type => type.Id == projected.Id);
                    if (index >= 0) catalog[index] = projected;
                    else catalog.Add(projected);

                    if (spec.Code == CoreRecordTypes.WorkTypeCode
                        && PreviousWorkLookupConflict(beforeUpdate, catalog) is { } reason)
                        conflicts.Add((spec.Code, reason));
                }
                catch (ConflictException error)
                {
                    conflicts.Add((spec.Code, error.Message));
                    break;
                }
            }
            return conflicts;
        }
        finally
        {
            foreach (var schema in schemas) schema.Dispose();
        }
    }

    private static string? PreviousRemovedFieldsConflict(DocumentType? original, DocumentType projected)
    {
        if (original is null) return null;
        var projectedKeys = DocumentTypeSchemaReader.OwnFields(projected.Schema).Select(field => field.Key).ToHashSet();
        var removed = DocumentTypeSchemaReader.OwnFields(original.Schema).Select(field => field.Key)
            .Where(key => !projectedKeys.Contains(key)).ToArray();
        return removed.Length == 0 ? null : $"Прежний проектор удалит существующие поля: {string.Join(", ", removed)}.";
    }

    private static string? PreviousWorkLookupConflict(IReadOnlyList<DocumentType> before,
        IReadOnlyList<DocumentType> projected)
    {
        if (CoreDirectories.Family(before, CoreRecordTypes.WorkTypeCode) is not { } workTypes) return null;
        var projectedById = projected.ToDictionary(type => type.Id);
        foreach (var original in workTypes.Values)
        {
            // 3.6.16 читает первые два identity. Канонические поля могут вытеснить ключи заказчика.
            var keys = SchemaTags.OrderedKeysWithTag(original, before, FunctionalTag.Identity).Take(2).ToArray();
            var next = SchemaTags.OrderedKeysWithTag(projectedById[original.Id], projected, FunctionalTag.Identity);
            if (!keys.SequenceEqual(next.Take(keys.Length)))
                return $"Прежний проектор изменит действующий ключ поиска у типа «{original.Name}»: {string.Join(", ", keys)}.";
        }
        return null;
    }

    private static DocumentType? ProjectPreviousCatalog(ModuleTypeSpec spec, IReadOnlyList<DocumentType> all,
        TagCatalog tags, ICollection<JsonDocument> schemas)
    {
        var matches = all.Where(type => string.Equals(type.Code, spec.Code, StringComparison.OrdinalIgnoreCase)).ToArray();
        // 3.6.16 выбирает по коду без учёта регистра и не переиспользует сохранённую цель.
        if (matches.Any(type => !string.Equals(type.Module, spec.Module, StringComparison.OrdinalIgnoreCase))) return null;
        var existing = matches.FirstOrDefault();
        var targets = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var field in spec.Fields.Where(field => field.Target is not null))
        {
            var target = all.FirstOrDefault(type => string.Equals(type.Code, field.Target, StringComparison.OrdinalIgnoreCase));
            if (target is null) return null;
            if (!CanUseTarget(spec, target))
                throw new ConflictException($"Тип «{target.Name}» несовместим с целью поля «{field.Key}».");
            targets[field.Key] = target.Id;
        }

        if (existing is null && all.Any(type =>
            string.Equals(type.Name.Trim(), spec.Name.Trim(), StringComparison.OrdinalIgnoreCase))) return null;
        var schema = JsonDocument.Parse(Schema(spec, existing?.Schema, targets, checkPreviousMetadata: true).ToJsonString());
        schemas.Add(schema);
        if (existing is not null)
        {
            EnsureCarrierUnchanged(existing, spec);
            EnsureKindUnchanged(existing, spec);
        }
        var projected = existing?.WithSchema(schema) ?? DocumentType.Create(spec.Name, spec.Code, spec.Kind,
            null, schema, spec.Module, TypeVisibility.Shared, storage: spec.Storage, editLevel: spec.Level);
        EnsureCardinalityHolds(tags, projected, all, spec);
        return projected;
    }

    // 3.6.16 читает moduleTitle только при непустом title, оба значения — строго как строки.
    private static void CheckPreviousTitle(JsonObject field, string key)
    {
        if (!string.IsNullOrEmpty(ReadProjectionFieldText(field, "title", checkPreviousMetadata: true, key: key)))
            _ = ReadProjectionFieldText(field, SchemaFieldModuleTitle.Property, checkPreviousMetadata: true, key: key);
    }

    private static string? ReadProjectionFieldText(JsonObject field, string property, bool checkPreviousMetadata,
        string? key = null)
    {
        try
        {
            return field[property]?.GetValue<string>();
        }
        catch (InvalidOperationException error) when (checkPreviousMetadata)
        {
            var location = string.IsNullOrEmpty(key) ? "поля" : $"поля «{key}»";
            throw new ConflictException($"Прежний проектор ожидает строку в свойстве «{property}» {location}.", error);
        }
    }

    /// <summary>Неизменённое заводское определение, которое проекция может воссоздать.</summary>
    public static bool IsInitialType(DocumentType type, ModuleTypeSpec spec, IReadOnlyList<DocumentType> all)
    {
        if (type.Code != spec.Code || type.Name != spec.Name || type.Kind != spec.Kind
            || type.Module != spec.Module || type.Storage != spec.Storage || type.EditLevel != spec.Level
            || spec.CanonicalId is not null || type.Visibility != TypeVisibility.Shared || type.ReadChannels.Count != 0
            || spec.Parent is not null || type.ParentId is not null || type.Group != spec.Group
            || type.IsAbstract || type.AllowsProxy || type.PluginBindings.RootElement.ValueKind != JsonValueKind.Array
            || type.PluginBindings.RootElement.GetArrayLength() != 0)
            return false;

        var fields = DocumentTypeSchemaReader.OwnFields(type.Schema);
        var targets = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var field in spec.Fields.Where(field => field.Target is not null || field.TargetRole is not null))
        {
            var saved = fields.FirstOrDefault(candidate => candidate.Key == field.Key)?.TypeId;
            if (saved is null || TargetOf(field, all, saved) is not { } target || target.Id != saved
                || !CanUseTarget(spec, target)) return false;
            targets[field.Key] = target.Id;
        }
        return JsonNode.DeepEquals(JsonNode.Parse(type.Schema.RootElement.GetRawText()), Schema(spec, null, targets));
    }
}
