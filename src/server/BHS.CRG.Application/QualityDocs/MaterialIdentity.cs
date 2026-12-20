using System.Text.Json;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Objects;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Schema;

namespace BHS.CRG.Application.QualityDocs;

/// <summary>
/// Какими полями опознаётся МАТЕРИАЛ при сопоставлении с документом качества (issue #569).
///
/// Тэг <see cref="FunctionalTag.Identity"/> живёт не только на материале: единица измерения
/// опознаётся своим наименованием, организация — сокращённым названием, и это правильно. Но раньше
/// все такие поля сваливались в один список и применялись к строкам материала — а в наборе данных
/// есть колонка «ЕдиницаИзмерения». В результате ключом КАЖДОЙ из 151 строки реестра материалов
/// становилась единица измерения: список схлопывался до четырёх («шт», «упак», «м», «компл»), а
/// связка, заведённая там, при генерации подтянула бы один сертификат ко всем материалам с этой
/// единицей.
///
/// Материал — это составной тип, который МОЖЕТ НЕСТИ документ качества, то есть имеет поле с тэгом
/// <see cref="FunctionalTag.MaterialQualityDocLink"/>. Его поля идентичности и берём.
/// </summary>
public static class MaterialIdentity
{
    /// <summary>Один ключ для сырой карточки и для ссылки, уже развёрнутой при генерации.</summary>
    public static string KeyOf(JsonElement row, IReadOnlyList<string> fields,
        IReadOnlySet<string>? referenceFields = null, Func<string, Guid?>? resolvedReference = null) =>
        ReadKey(row, fields, referenceFields, (_, field) => resolvedReference?.Invoke(field));

    private static string ReadKey(JsonElement row, IReadOnlyList<string> fields, IReadOnlySet<string>? referenceFields,
        Func<JsonElement, string, Guid?>? resolvedReference = null, Func<JsonElement, JsonElement>? resolveValue = null) =>
        IdentityKey.From(fields, field =>
    {
        if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty(field, out var value)) return null;
        if (resolveValue is not null) value = resolveValue(value);
        if (value.ValueKind == JsonValueKind.String) return value.GetString();
        if (referenceFields?.Contains(field) != true) return null;
        return (ReferenceOf(value) ?? resolvedReference?.Invoke(value, field))?.ToString();
    });

    internal static Guid? ReferenceOf(JsonElement value, string? marker = null) => CatalogRefs.EntryId(value)
        ?? (marker is not null && value.ValueKind == JsonValueKind.Object && value.TryGetProperty(marker, out var entry)
            && entry.ValueKind == JsonValueKind.String && Guid.TryParse(entry.GetString(), out var id) ? id : null);

    internal static IEnumerable<Guid> ReferenceIdsIn(JsonElement value, string? marker)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            if (ReferenceOf(value, marker) is { } id) yield return id;
            foreach (var property in value.EnumerateObject())
                foreach (var child in ReferenceIdsIn(property.Value, marker)) yield return child;
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
                foreach (var child in ReferenceIdsIn(item, marker)) yield return child;
        }
    }

    internal static MaterialMatchKeys MatchKeysOf(JsonElement row, IReadOnlyList<string> fields,
        IReadOnlySet<string>? referenceFields, string? marker = null, Func<JsonElement, JsonElement>? resolveValue = null)
    {
        var current = ReadKey(row, fields, referenceFields, (value, _) => ReferenceOf(value, marker), resolveValue);
        // Редактор прежних связей оставлял ссылочные компоненты пустыми.
        var legacy = referenceFields is { Count: > 0 } ? ReadKey(row, fields, null, resolveValue: resolveValue) : current;
        return new(current, legacy);
    }

    public static IReadOnlyDictionary<Guid, IReadOnlySet<string>> ReferenceFieldsOf(IReadOnlyList<DocumentType> types)
    {
        var byId = types.ToDictionary(type => type.Id);
        var parents = types.Where(type => type.ParentId is { } parent && byId.ContainsKey(parent))
            .ToDictionary(type => type.Id, type => type.ParentId!.Value);
        var materialIds = MaterialKeySchema.IncludeBaseTypes(
            types.Where(type => IsMaterial(type, types)).Select(type => type.Id), parents);
        return types.Where(type => materialIds.Contains(type.Id)).ToDictionary(type => type.Id, type =>
        {
            var keys = SchemaTags.OrderedKeysWithTag(type, types, FunctionalTag.Identity).ToHashSet();
            return (IReadOnlySet<string>)DocumentTypeSchemaReader.EffectiveFields(type.Id, byId)
                .Where(field => keys.Contains(field.Key) && field.Type == "complex").Select(field => field.Key).ToHashSet();
        });
    }

    /// <summary>
    /// Тип-материал: несёт поле документа качества сам или унаследовал его.
    ///
    /// Наследование учитываем не «на будущее»: клиент решает тот же вопрос через
    /// <c>resolveEffectiveFields</c>, то есть по всей цепочке. Разойдись эти две семантики —
    /// подтип материала показывался бы на вкладке, но при генерации не сопоставлялся, и документ
    /// качества молча не попал бы в PDF при здоровом виде в UI.
    /// </summary>
    public static bool IsMaterial(DocumentType type, IReadOnlyList<DocumentType> allTypes)
        => SchemaTags.TaggedFieldsInSchemaOrder(type, allTypes)
            .Any(f => f.Tag.Code == FunctionalTag.MaterialQualityDocLink);

    /// <summary>
    /// Ключи полей идентичности у типов, способных нести документ качества, — В ПОРЯДКЕ компонентов
    /// составного ключа (issue #583): сначала параметр тэга («identity:1» перед «identity:2»), затем
    /// поля без номера.
    ///
    /// Номер сравнивается СКВОЗЬ типы, а не внутри каждого: пользователь видит номера как сквозную
    /// нумерацию компонентов ключа, и «identity:1» подтипа кабеля обязан стоять перед «identity:2»
    /// базового материала, иначе номера означали бы разное в зависимости от того, где поле объявлено.
    ///
    /// Типы обходятся по идентификатору, а не в порядке выдачи хранилища: порядок строк без ORDER BY
    /// не гарантирован, а от него зависят ключи ВСЕХ материалов — «плавающий» порядок означал бы, что
    /// связки перестают находиться после перезапуска и никто не понимает почему. Сравнение —
    /// ПОСТРОКОВОЕ (ordinal), а не <see cref="Guid.CompareTo(Guid)" />: те же ключи строит клиент
    /// (<c>materialIdentityKeys</c>), а он умеет сравнивать идентификаторы только строками. Разойдись
    /// эти два порядка — ключ связки, заведённой в UI, не совпал бы с ключом на генерации.
    /// </summary>
    public static string[] KeysOf(IReadOnlyList<DocumentType> allTypes)
        => [.. allTypes
            .Where(t => IsMaterial(t, allTypes))
            .OrderBy(t => t.Id.ToString(), StringComparer.Ordinal)
            .SelectMany((t, typeIndex) => SchemaTags.TaggedFieldsInSchemaOrder(t, allTypes)
                .Select((f, fieldIndex) => (f.Key, f.Tag, typeIndex, fieldIndex)))
            .Where(x => x.Tag.Code == FunctionalTag.Identity)
            .OrderBy(x => x.Tag.SortKey)
            .ThenBy(x => x.typeIndex)
            .ThenBy(x => x.fieldIndex)   // стабильность: поля без номера идут в порядке схемы
            .Select(x => x.Key)
            .Distinct()];

    /// <summary>Назначения позиций общего ключа по эффективным схемам материалов.</summary>
    internal static HistorySlots HistorySlotsOf(IReadOnlyList<DocumentType> types, IReadOnlySet<Guid> unitTypes)
    {
        var byId = types.ToDictionary(type => type.Id);
        var nomenclature = RoleResolution.Role(FunctionalTag.RoleNomenclature, types);
        var keys = KeysOf(types);
        var referenceFields = ReferenceFieldsOf(types);
        var shapes = types.Where(type => IsMaterial(type, types)).Select(type =>
        {
            var taggedUnits = SchemaTags.TaggedFieldsInSchemaOrder(type, types)
                .Where(field => field.Tag.Code == FunctionalTag.NomenclatureUnit).Select(field => field.Key).ToHashSet();
            var references = referenceFields[type.Id];
            // Текстовое значение участвует в общем ключе и без локального тэга identity.
            return DocumentTypeSchemaReader.EffectiveFields(type.Id, byId)
                .Select(field => (field.Key, IsUnit: IsHistoryUnitField(field, taggedUnits, unitTypes, nomenclature, byId),
                    IsText: field.Type is "string" or "text" or "primitive",
                    IsReference: references.Contains(field.Key),
                    Target: references.Contains(field.Key) ? field.TypeId : null))
                .ToDictionary(field => field.Key);
        }).ToArray();
        var fieldSlots = keys.Select((key, slot) => (key, slot)).ToDictionary(pair => pair.key, pair => pair.slot);
        var bySlot = shapes.SelectMany(shape => shape.Values).ToLookup(field => field.Key);
        var slots = keys.Select(key =>
        {
            var fields = bySlot[key];
            return (TextUnit: fields.Any(field => field.IsText && field.IsUnit) || fields.Any() && fields.All(field => field.IsUnit),
                TextProduct: fields.Any(field => field.IsText && !field.IsUnit),
                Text: fields.Any(field => field.IsText), Reference: fields.Any(field => field.IsReference),
                Targets: fields.Select(field => field.Target).OfType<Guid>().ToHashSet());
        }).ToArray();
        var positions = Enumerable.Range(0, keys.Length);
        var shared = positions.Where(slot => slots[slot].TextUnit && slots[slot].TextProduct);
        return new(keys.Length,
            positions.Where(slot => slots[slot].TextUnit).ToHashSet(),
            positions.Where(slot => slots[slot] is { Text: true, Reference: false }).ToHashSet(),
            positions.Where(slot => slots[slot] is { Text: true, Reference: true }).ToHashSet(),
            positions.Where(slot => slots[slot].Targets.Count > 0).ToDictionary(slot => slot, slot => slots[slot].Targets),
            shared.ToDictionary(slot => slot, slot => shapes
                .Where(shape => shape.TryGetValue(keys[slot], out var field) && field.IsText)
                .Select(shape => (shape[keys[slot]].IsUnit, shape.Keys.Where(fieldSlots.ContainsKey)
                    .Select(key => fieldSlots[key]).ToHashSet())).ToArray()));
    }

    private static bool IsHistoryUnitField(SchemaFieldInfo field, IReadOnlySet<string> tagged, IReadOnlySet<Guid> unitTypes,
        ResolvedRole nomenclature, IReadOnlyDictionary<Guid, DocumentType> byId)
    {
        if (field.TypeId is not { } target || !DocumentTypeSchemaReader.IsSingleComposite(field.Type))
            return tagged.Contains(field.Key) || CoreDirectories.IsLegacyUnitIdentityName(field.Key)
                || CoreDirectories.IsLegacyUnitIdentityName(field.Title);
        return !nomenclature.Family.ContainsKey(target)
            && (nomenclature.Root is null || !DocumentTypeSchemaReader.IsSameOrDescendant(nomenclature.Root.Id, target, byId))
            && (tagged.Contains(field.Key) || unitTypes.Contains(target));
    }

    internal enum HistoryTextKind { Product, Unit, Ambiguous }

    internal sealed record HistorySlots(int Count, HashSet<int> TextUnits, HashSet<int> Text, HashSet<int> Mixed,
        Dictionary<int, HashSet<Guid>> CatalogTypes, Dictionary<int, (bool Unit, HashSet<int> Slots)[]> SharedText)
    {
        public HistoryTextKind TextKind(int slot, IReadOnlyList<int> populated)
        {
            if (!TextUnits.Contains(slot)) return HistoryTextKind.Product;
            if (!SharedText.TryGetValue(slot, out var shapes)) return HistoryTextKind.Unit;
            // Заполненные компоненты плоского ключа сужают набор возможных схем.
            var roles = shapes.Where(shape => populated.All(shape.Slots.Contains)).Select(shape => shape.Unit).Distinct().ToArray();
            if (roles.Length != 1) return HistoryTextKind.Ambiguous;
            return roles[0] ? HistoryTextKind.Unit : HistoryTextKind.Product;
        }
    }

    /// <summary>
    /// Заполнено ли у материала поле документа качества.
    ///
    /// Один предикат на подмешивание и на проверку: резолвер по нему решает, не перетереть ли
    /// заданное вручную, а сканер — не предупредить ли о пропаже. Пока копий было две, они
    /// разошлись на пустом массиве — тот считался заполненным у резолвера и пустым у сканера, то
    /// есть материал одновременно получал предупреждение «привязка не найдена» и пропускался при
    /// подмешивании существующей связки.
    /// </summary>
    public static bool HasQualityDoc(JsonElement item, string field)
        => HasQualityDoc(item, field, documentSourceKey: null);

    internal static bool HasQualityDoc(JsonElement item, string field, string? documentSourceKey)
    {
        if (!item.TryGetProperty(field, out var v)) return false;
        return v.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => false,
            JsonValueKind.String => !string.IsNullOrWhiteSpace(v.GetString()),
            JsonValueKind.Object when documentSourceKey is not null =>
                v.EnumerateObject().Any(property => !property.NameEquals(documentSourceKey)),
            JsonValueKind.Object => v.EnumerateObject().Any(),
            JsonValueKind.Array => v.GetArrayLength() > 0,
            _ => true,
        };
    }

    /// <summary>
    /// Ключ поля, в которое подмешивается документ качества (тэг material.qualityDocLink).
    ///
    /// <para>Типы — по идентификатору, как у <see cref="KeysOf" />, а не в порядке выдачи хранилища
    /// (ревью PR #1451): тэг может стоять у разных полей разных типов, и без порядка документ качества
    /// подмешивался бы на одной базе в одно поле, а на копии после pg_restore — в другое.</para>
    /// </summary>
    public static string? QualityDocFieldOf(IReadOnlyList<DocumentType> allTypes)
        => allTypes
            .OrderBy(t => t.Id.ToString(), StringComparer.Ordinal)
            .SelectMany(t => SchemaTags.TaggedFields(t, allTypes))
            .Where(f => f.Tag == FunctionalTag.MaterialQualityDocLink)
            .Select(f => f.Key)
            .FirstOrDefault();
}

internal readonly record struct MaterialMatchKeys(string Current, string Legacy)
{
    public IEnumerable<string> InPriorityOrder()
    {
        if (!IdentityKey.IsEmpty(Current)) yield return Current;
        if (Legacy != Current && !IdentityKey.IsEmpty(Legacy)) yield return Legacy;
    }
}
