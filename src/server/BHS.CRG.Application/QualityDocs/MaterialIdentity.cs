using System.Text.Json;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Generation;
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
            && entry.ValueKind == JsonValueKind.String && entry.TryGetGuid(out var id) ? id : null);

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

    public static bool NeedsReferenceProvenance(IReadOnlyList<DocumentType> types) =>
        ReferenceFieldsOf(types).Values.Any(fields => fields.Count > 0);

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
    internal static (HashSet<int> Units, HashSet<int> Text, HashSet<int> Mixed, HistoryArticleSlots Articles,
        Dictionary<int, HashSet<Guid>> CatalogTypes) HistorySlotsOf(
        IReadOnlyList<DocumentType> types, IReadOnlySet<Guid> unitTypes)
    {
        var byId = types.ToDictionary(type => type.Id);
        var nomenclature = RoleResolution.Role(FunctionalTag.RoleNomenclature, types);
        var keys = KeysOf(types);
        var keySet = keys.ToHashSet();
        var tagged = types.Select(type => (type.Id, Tags: SchemaTags.TaggedFieldsInSchemaOrder(type, types)))
            .Select(type => (type.Id, type.Tags,
                IsMaterial: type.Tags.Any(field => field.Tag.Code == FunctionalTag.MaterialQualityDocLink))).ToArray();
        var parents = types.Where(type => type.ParentId is { } parent && byId.ContainsKey(parent))
            .ToDictionary(type => type.Id, type => type.ParentId!.Value);
        var materialTypes = MaterialKeySchema.IncludeBaseTypes(tagged.Where(type => type.IsMaterial).Select(type => type.Id), parents);
        var fields = tagged.Where(type => materialTypes.Contains(type.Id))
            .SelectMany(type =>
            {
                var identity = type.Tags.Where(field => field.Tag.Code == FunctionalTag.Identity)
                    .Select(field => field.Key).ToHashSet();
                var taggedUnits = type.Tags.Where(field => field.Tag.Code == FunctionalTag.NomenclatureUnit)
                    .Select(field => field.Key).ToHashSet();
                var taggedArticles = type.Tags.Where(field => field.Tag.Code == FunctionalTag.NomenclatureArticle)
                    .Select(field => field.Key).ToHashSet();
                // Текстовое значение участвует в общем ключе и без локального тэга identity.
                return DocumentTypeSchemaReader.EffectiveFields(type.Id, byId).Where(field => keySet.Contains(field.Key))
                    .Select(field => (type.Id, field.Key, type.IsMaterial, IsUnit: IsUnitField(field, taggedUnits),
                        IsText: field.Type is "string" or "text" or "primitive",
                        IsArticle: taggedArticles.Contains(field.Key) || taggedArticles.Count == 0
                            && CoreDirectories.IsLegacyArticleField(field.Key, field.Title),
                        IsReference: field.Type == "complex" && identity.Contains(field.Key),
                        Target: field.Type == "complex" && identity.Contains(field.Key) ? field.TypeId : null));
            })
            .ToLookup(field => field.Key);
        var unitSlots = new HashSet<int>();
        var textSlots = new HashSet<int>();
        var mixedSlots = new HashSet<int>();
        var articleSlots = new HistoryArticleSlots();
        var catalogTypes = new Dictionary<int, HashSet<Guid>>();
        for (var slot = 0; slot < keys.Length; slot++)
        {
            foreach (var field in fields[keys[slot]])
                articleSlots.Add(field.Id, slot, field.IsText, field.IsArticle);
            var definitions = fields[keys[slot]].Where(field => field.IsMaterial).ToArray();
            if (definitions.Any() && definitions.All(field => field.IsUnit)) unitSlots.Add(slot);
            if (definitions.Any(field => field.IsText))
            {
                if (definitions.Any(field => field.IsReference)) mixedSlots.Add(slot);
                else textSlots.Add(slot);
            }
            var targets = definitions.Select(field => field.Target).OfType<Guid>().ToHashSet();
            if (targets.Count > 0) catalogTypes.Add(slot, targets);
        }
        return (unitSlots, textSlots, mixedSlots, articleSlots, catalogTypes);

        bool IsUnitField(SchemaFieldInfo field, IReadOnlySet<string> tagged)
        {
            if (field.TypeId is not { } target || !DocumentTypeSchemaReader.IsSingleComposite(field.Type))
                return tagged.Contains(field.Key) || CoreDirectories.IsLegacyUnitIdentityName(field.Key)
                    || CoreDirectories.IsLegacyUnitIdentityName(field.Title);
            return !nomenclature.Family.ContainsKey(target)
                && (nomenclature.Root is null || !DocumentTypeSchemaReader.IsSameOrDescendant(nomenclature.Root.Id, target, byId))
                && (tagged.Contains(field.Key) || unitTypes.Contains(target));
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
    public static bool HasQualityDoc(JsonElement item, string field, Func<JsonElement, JsonElement>? resolveValue = null)
    {
        if (!item.TryGetProperty(field, out var v)) return false;
        v = resolveValue?.Invoke(v) ?? v;
        return HasQualityValue(v);
    }

    internal static bool HasQualityValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => false,
        JsonValueKind.String => !string.IsNullOrWhiteSpace(value.GetString()),
        JsonValueKind.Object => value.EnumerateObject().Any(),
        JsonValueKind.Array => value.GetArrayLength() > 0,
        _ => true,
    };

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

/// <summary>Один ключ может означать артикул, партию или склад в разных типах материалов.</summary>
internal sealed class HistoryArticleSlots
{
    private readonly Dictionary<Guid, HashSet<int>> fields = [];
    private readonly Dictionary<Guid, HashSet<int>> articles = [];
    private readonly Dictionary<int, HashSet<Guid>> textTypes = [];

    public void Add(Guid typeId, int slot, bool isText, bool isArticle)
    {
        if (!fields.TryGetValue(typeId, out var slots)) fields[typeId] = slots = [];
        slots.Add(slot);
        if (!isText) return;
        if (!textTypes.TryGetValue(slot, out var types)) textTypes[slot] = types = [];
        types.Add(typeId);
        if (!isArticle) return;
        if (!articles.TryGetValue(typeId, out var keys)) articles[typeId] = keys = [];
        keys.Add(slot);
    }

    public IReadOnlySet<int> For(Guid? typeId, string[] parts, IEnumerable<int> uuidSlots)
    {
        if (typeId is not null) return uuidSlots.Where(ForType(typeId).Contains).ToHashSet();
        // Старый клиент передаёт плоский ключ. Учитываем все схемы, которые могут
        // заполнить его позиции, в том числе поля без собственного тэга identity.
        var result = new HashSet<int>();
        foreach (var slot in uuidSlots)
        {
            if (!textTypes.TryGetValue(slot, out var types)) continue;
            var possible = types.Where(type => parts.Index().All(part =>
                part.Item.Length == 0 || fields[type].Contains(part.Index))).ToArray();
            var candidates = possible.Length > 0 ? possible : types.AsEnumerable();
            if (candidates.All(type => articles.GetValueOrDefault(type)?.Contains(slot) == true))
                result.Add(slot);
        }
        return result;
    }

    public IReadOnlySet<int> ForType(Guid? typeId) => typeId is { } id ? articles.GetValueOrDefault(id) ?? [] : [];
}

internal readonly record struct MaterialMatchKeys(string Current, string Legacy)
{
    public IEnumerable<string> InPriorityOrder()
    {
        if (!IdentityKey.IsEmpty(Current)) yield return Current;
        if (Legacy != Current && !IdentityKey.IsEmpty(Legacy)) yield return Legacy;
    }
}
