using System.Globalization;
using System.Text.Json;
using BHS.CRG.Application.Objects;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Schema;

namespace BHS.CRG.Application.Documents;

/// <summary>
/// Справочники ядра, которые код читает ПО СМЫСЛУ — вид работы, единица измерения, сотрудник
/// (ТЗ CORE-20.4, PLAN-6.1, PLAN-16): их находят дверь видов работ и порты модулей.
///
/// <para><b>Справочник — по коду, поле — по тэгу или цели, а не по ключу.</b> Код типа постоянен, а
/// ключи полей заказчик вправе переименовать (уровень «расширяемый», CORE-19): единица, прочитанная
/// по ключу «ЕдиницаИзмерения», после переименования поля молча пропала бы из позиции перечня.</para>
/// </summary>
public static class CoreDirectories
{
    /// <summary>
    /// Тип справочника по коду и его подтипы — запись подтипа остаётся записью справочника, как у
    /// ролей (<see cref="RoleResolution" />). <c>null</c> — справочника на экземпляре нет: «не заведён»
    /// и «записей нет» — разные ответы, и выбирает между ними звавший.
    /// </summary>
    public static IReadOnlyDictionary<Guid, DocumentType>? Family(IReadOnlyList<DocumentType> all, string code)
    {
        var root = all.FirstOrDefault(t => t.Code == code);
        if (root is null) return null;
        var byId = all.ToDictionary(t => t.Id);
        return all.Where(t => DocumentTypeSchemaReader.IsSameOrDescendant(t.Id, root.Id, byId))
            .ToDictionary(t => t.Id);
    }

    internal static bool IsLegacyArticleField(string key, string? title) =>
        key.Contains("артикул", StringComparison.OrdinalIgnoreCase)
        || title?.Contains("артикул", StringComparison.OrdinalIgnoreCase) == true;

    internal static bool IsUnitFieldName(string? name) => name is not null
        && (name.StartsWith("единиц", StringComparison.OrdinalIgnoreCase) || IsUnitAbbreviation(name));

    internal static bool IsLegacyUnitIdentityName(string? name) => name is not null
        && (name.Trim().Replace(" ", "", StringComparison.Ordinal).ToUpperInvariant().Replace('Ё', 'Е')
            is "ЕДИНИЦА" or "ЕДИНИЦЫ" or "ЕДИНИЦАИЗМЕРЕНИЯ" or "ЕДИНИЦЫИЗМЕРЕНИЯ" or "ЕДИНИЦАУЧЕТА"
            || IsUnitAbbreviation(name));

    private static bool IsUnitAbbreviation(string name) =>
        name.StartsWith("ед. ", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("едизм", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("едпоставщика", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("uom", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith("uom", StringComparison.OrdinalIgnoreCase)
        || name.Equals("ед", StringComparison.OrdinalIgnoreCase);

    internal static HashSet<Guid> KnownUnitTypes(IReadOnlyList<DocumentType> all)
    {
        var nomenclature = RoleResolution.Role(FunctionalTag.RoleNomenclature, all).Family;
        var directories = all.Where(type => RoleResolution.IsDirectory(type) && !nomenclature.ContainsKey(type.Id)).ToArray();
        var candidates = directories.Where(type => type.Code.Equals(CoreRecordTypes.UnitCode, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var system = candidates.FirstOrDefault(type => type.Code == CoreRecordTypes.UnitCode)
            ?? (candidates.Length == 1 ? candidates[0] : null);
        var roots = directories.Where(type => !type.Code.Equals(CoreRecordTypes.UnitCode, StringComparison.OrdinalIgnoreCase)
            && (IsUnitFieldName(type.Code) || IsUnitFieldName(type.Name)
                || type.Code.Equals("ОКЕИ", StringComparison.OrdinalIgnoreCase)
                || type.Code.Equals("OKEI", StringComparison.OrdinalIgnoreCase)
                || type.Name.StartsWith("справочник единиц", StringComparison.OrdinalIgnoreCase)
                || type.Name.StartsWith("классификатор единиц", StringComparison.OrdinalIgnoreCase)
                || type.Name.Contains("классификатор единиц измерения", StringComparison.OrdinalIgnoreCase)))
            .Select(type => type.Id).ToHashSet();
        var byId = all.ToDictionary(type => type.Id);
        return directories.Where(type => system is not null && DocumentTypeSchemaReader.IsSameOrDescendant(type.Id, system.Id, byId)
            || roots.Any(id => DocumentTypeSchemaReader.IsSameOrDescendant(type.Id, id, byId)))
            .Select(type => type.Id).ToHashSet();
    }

    /// <summary>Строковое значение поля; пустое и отсутствующее — <c>null</c>. Число — его записью.</summary>
    public static string? Text(JsonElement data, string? key) =>
        Value(data, key) switch
        {
            { ValueKind: JsonValueKind.String } s when !string.IsNullOrWhiteSpace(s.GetString()) => s.GetString()!.Trim(),
            { ValueKind: JsonValueKind.Number } n => n.GetRawText(),
            _ => null,
        };

    /// <summary>Признак: <c>true</c> только у настоящего <c>true</c> — незаполненный признак не поставлен.</summary>
    public static bool Flag(JsonElement data, string? key) => Value(data, key) is { ValueKind: JsonValueKind.True };

    /// <summary>
    /// Дата поля (<c>yyyy-MM-dd</c>, с временем или без). Негодная запись — <c>null</c>, как и пустая:
    /// дату в форму вводит человек, и отказ всего ответа из-за одной карточки закрыл бы модулю весь
    /// справочник.
    /// </summary>
    public static DateOnly? Date(JsonElement data, string? key) =>
        Text(data, key) is { Length: >= 10 } text
        && DateOnly.TryParseExact(text[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : null;

    /// <summary>
    /// Запись, на которую ссылается поле: <c>{"$ref":"catalog","entryId":…}</c>. Значение, вписанное
    /// в поле объектом без ссылки, записи не называет — <c>null</c>.
    /// </summary>
    public static Guid? Reference(JsonElement data, string? key) =>
        Value(data, key) is { } v ? CatalogRefs.EntryId(v) : null;

    /// <summary>
    /// Ключ первого поля с тэгом — в эффективном составе типа: тэги ближнего типа побеждают, а поле,
    /// которое подтип исключил (<c>excludedFields</c>), не находится — его у типа нет, как нет в форме.
    /// </summary>
    public static string? TaggedKey(DocumentType type, IReadOnlyList<DocumentType> all, string tag) =>
        SchemaTags.TaggedFieldsInSchemaOrder(type, all).Where(f => f.Tag.Code == tag).Select(f => f.Key).FirstOrDefault();

    private static JsonElement? Value(JsonElement data, string? key) =>
        key is not null && data.ValueKind == JsonValueKind.Object && data.TryGetProperty(key, out var value)
            ? value
            : null;
}

/// <summary>
/// Где у вида работы лежат его части (ТЗ CORE-8, PLAN-6.1): код и наименование — компоненты ключа
/// идентичности (<c>identity:1</c>, <c>identity:2</c>), единица — поле, ЦЕЛЬ которого — справочник
/// единиц, признаки — по тэгам <c>work.*</c>. <c>null</c> у части — в схеме её нет.
/// </summary>
public sealed record WorkTypeKeys(
    string? Code, string? Name, string? Unit, string? RequiresLocation, string? RequiresMaterials, string? ProducesId)
{
    private const string CanonicalCode = "Код";
    private const string CanonicalName = "Наименование";

    public string? WriteCode { get; private init; }
    public string? WriteName { get; private init; }

    private string[] ProjectedUnitKeys { get; init; } = [];
    private string?[] UnitReadOrder { get; init; } = [];

    // Прежняя короткая форма писала «Код» даже там, где схема называла это поле иначе.
    public string? ReadCodeKey(JsonElement data) =>
        CoreDirectories.Text(data, Code) is null && CoreDirectories.Text(data, CanonicalCode) is not null
            ? CanonicalCode : Code;

    public string? ReadUnitKey(JsonElement data) =>
        ReadProjectedUnitKey(data) ?? UnitReadOrder.FirstOrDefault(key => UnitId(data, key) is not null);

    private string? ReadProjectedUnitKey(JsonElement data)
    {
        string? projectedKey = null;
        Guid? projectedId = null;
        foreach (var key in ProjectedUnitKeys)
        {
            if (UnitId(data, key) is not { } id) continue;
            if (projectedId is { } previous && previous != id) return null;
            projectedKey ??= key;
            projectedId = id;
        }
        return projectedKey;
    }

    private static Guid? UnitId(JsonElement data, string? key) =>
        CoreDirectories.Reference(data, key) is { } id && id != Guid.Empty ? id : null;

    /// <param name="unitTypes">Тип единиц и его подтипы: цель поля сверяется с ними.</param>
    public static WorkTypeKeys Of(DocumentType type, IReadOnlyList<DocumentType> all, IReadOnlyCollection<Guid> unitTypes)
    {
        var tagged = SchemaTags.TaggedFieldsInSchemaOrder(type, all);
        string? Tagged(string tag) => tagged.Where(f => f.Tag.Code == tag).Select(f => f.Key).FirstOrDefault();
        var fields = DocumentTypeSchemaReader.EffectiveFields(type.Id, all.ToDictionary(t => t.Id));
        var writableText = fields.Where(field => field.Type is "string" or "text" && CanWrite(field))
            .Select(field => field.Key).ToHashSet(StringComparer.Ordinal);
        var legacyCode = writableText.Contains(CanonicalCode) ? CanonicalCode : null;
        var legacyName = writableText.Contains(CanonicalName) ? CanonicalName : null;
        var (code, name) = IdentityKeys(tagged, legacyCode, legacyName);
        var (unit, projectedUnitKeys, unitReadOrder) = UnitKeys(fields, unitTypes);

        return new WorkTypeKeys(code, name, unit,
            Tagged(FunctionalTag.WorkRequiresLocation), Tagged(FunctionalTag.WorkRequiresMaterials),
            Tagged(FunctionalTag.WorkProducesId))
        {
            WriteCode = code is not null && writableText.Contains(code) ? code : legacyCode,
            WriteName = name is not null && writableText.Contains(name) ? name : legacyName,
            ProjectedUnitKeys = projectedUnitKeys,
            UnitReadOrder = unitReadOrder,
        };
    }

    private static (string? Code, string? Name) IdentityKeys(
        IReadOnlyList<(string Key, TagCode Tag)> tagged, string? legacyCode, string? legacyName)
    {
        var identity = tagged.Where(field => field.Tag.Code == FunctionalTag.Identity)
            .OrderBy(field => field.Tag.SortKey).Take(2).ToArray();
        if (identity.Length == 0) return (legacyCode, legacyName);
        if (identity.Length == 2) return (identity[0].Key, identity[1].Key);

        var (key, tag) = identity[0];
        if (tag.Order == 2 || (tag.Order != 1 && key == CanonicalName))
            return (legacyCode == key ? null : legacyCode, key);
        return (key, legacyName == key ? null : legacyName);
    }

    private static (string? WriteKey, string[] Projected, string?[] ReadOrder) UnitKeys(
        IReadOnlyList<SchemaFieldInfo> fields, IReadOnlyCollection<Guid> unitTypes)
    {
        var readable = fields.Where(field => DocumentTypeSchemaReader.IsSingleComposite(field.Type)
            && field.TypeId is { } target && unitTypes.Contains(target)).ToArray();
        var complex = readable.Where(field => field.Type == "complex" && CanWrite(field)).ToArray();
        var projected = complex.Where(field => field.ReferenceOnly).Select(field => field.Key).ToArray();
        var previous = readable.FirstOrDefault(field => !projected.Contains(field.Key))?.Key;
        var canonical = readable.FirstOrDefault(field => field.Key == CoreRecordTypes.UnitCode);
        // Старая короткая форма писала в каноническое поле, а порт читал первое поле с этой целью.
        // Для записи нужна однозначная схема. При чтении учитываются уже сохранённые ссылки.
        if (projected is [var projectedKey])
            return (projectedKey, projected, [previous, canonical?.Key]);

        var unit = canonical is not null && CanWrite(canonical) ? canonical.Key : null;
        if (unit is null && complex is [{ Key: var soleKey }]) unit = soleKey;
        return (unit, projected, [previous, canonical?.Key, unit, .. projected]);
    }

    private static bool CanWrite(SchemaFieldInfo field) => !field.Computed && !field.Locked;
}
