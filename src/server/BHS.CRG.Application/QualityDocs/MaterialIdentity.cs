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
        var fieldSlots = keys.Select((key, slot) => (key, slot)).ToDictionary(pair => pair.key, pair => pair.slot);
        var referenceFields = ReferenceFieldsOf(types);
        var typedShapes = types.Where(type => referenceFields.ContainsKey(type.Id)).ToDictionary(type => type.Id, type =>
        {
            var taggedUnits = SchemaTags.TaggedFieldsInSchemaOrder(type, types)
                .Where(field => field.Tag.Code == FunctionalTag.NomenclatureUnit).Select(field => field.Key).ToHashSet();
            var references = referenceFields[type.Id];
            // Текстовое значение участвует в общем ключе и без локального тэга identity.
            return DocumentTypeSchemaReader.EffectiveFields(type.Id, byId)
                .Where(field => fieldSlots.ContainsKey(field.Key))
                .ToDictionary(field => fieldSlots[field.Key], field => new HistoryField(
                    IsHistoryUnitField(field, taggedUnits, unitTypes, nomenclature, byId),
                    field.Type is "string" or "text" or "primitive", references.Contains(field.Key), field.TypeId));
        });
        var shapes = types.Where(type => IsMaterial(type, types)).Select(type => typedShapes[type.Id]).ToArray();
        var positions = Enumerable.Range(0, keys.Length);
        var bySlot = shapes.SelectMany(shape => shape).ToLookup(field => field.Key, field => field.Value);
        var slots = positions.Select(slot =>
        {
            var fields = bySlot[slot];
            return (Unit: fields.Any(field => field.Unit),
                Product: fields.Any(field => !field.Unit && (field.Text || field.Reference)),
                LegacyTextUnit: fields.Any(field => field.Text && field.Unit) && !fields.Any(field => field.Text && !field.Unit),
                Text: fields.Any(field => field.Text), Reference: fields.Any(field => field.Reference),
                Targets: fields.Where(field => field.Reference).Select(field => field.Target).OfType<Guid>().ToHashSet());
        }).ToArray();
        return new(keys.Length,
            positions.Where(slot => slots[slot].Unit).ToHashSet(),
            positions.Where(slot => slots[slot] is { Text: true, Reference: false }).ToHashSet(),
            positions.Where(slot => slots[slot] is { Text: true, Reference: true }).ToHashSet(),
            positions.Where(slot => slots[slot].Targets.Count > 0).ToDictionary(slot => slot, slot => slots[slot].Targets),
            positions.Where(slot => slots[slot] is { Unit: true, Product: true }).ToHashSet(),
            positions.Where(slot => slots[slot].LegacyTextUnit).ToHashSet(), shapes, typedShapes);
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
    internal enum HistoryUuidKind { Reference, Text, Ambiguous }
    internal readonly record struct HistoryField(bool Unit, bool Text, bool Reference, Guid? Target);

    internal sealed record HistorySlots(int Count, HashSet<int> Units, HashSet<int> Text, HashSet<int> Mixed,
        Dictionary<int, HashSet<Guid>> CatalogTypes, HashSet<int> SharedText, HashSet<int> LegacyTextUnits,
        Dictionary<int, HistoryField>[] Shapes, Dictionary<Guid, Dictionary<int, HistoryField>> TypedShapes)
    {
        public HistoryField? DeclaredField(int slot, Guid? typeId) =>
            typeId is { } id && TypedShapes.TryGetValue(id, out var shape) && shape.TryGetValue(slot, out var field)
                ? field : null;

        public bool MayBeReference(int slot, MaterialLinkSnapshot? roles) =>
            roles?.ConfirmsArticle(slot) != true && (DeclaredField(slot, roles?.MaterialTypeId) switch
            {
                { Reference: true } => true,
                { Text: true } => false,
                _ => !Text.Contains(slot),
            });

        public int[] PopulatedPositions(string[] parts) => Enumerable.Range(0, Math.Min(Count, parts.Length))
            .Where(slot => parts[slot].Length > 0).ToArray();

        public (HashSet<int> Text, HashSet<int> References) StableFields(
            IReadOnlyList<int> populated, IReadOnlyDictionary<int, Guid> confirmedTypes,
            IReadOnlyDictionary<Guid, DocumentType> types)
        {
            var text = Text.Where(slot => !Units.Contains(slot)).ToHashSet();
            var references = new HashSet<int>();
            // Новое имя не меняет заполненные позиции и уже подтверждённые ссылки.
            // Оно может изменить предпочтение между оставшимися схемами.
            var possible = CoveringShapes(populated).Where(shape => MatchingReferences(shape, confirmedTypes, types) >= 0).ToArray();
            if (possible.Length > 0)
            {
                var variableSlots = Mixed.Union(SharedText);
                text.UnionWith(variableSlots.Where(slot => possible.All(shape =>
                    shape.GetValueOrDefault(slot) is { Text: true, Unit: false, Reference: false })));
                references.UnionWith(variableSlots.Where(slot => possible.All(shape =>
                    shape.GetValueOrDefault(slot) is { Text: false, Unit: false, Reference: true })));
            }
            return (text, references);
        }

        private IEnumerable<Dictionary<int, HistoryField>> CoveringShapes(IReadOnlyList<int> populated) =>
            Shapes.Where(shape => populated.All(shape.ContainsKey));

        public Dictionary<int, HistoryField>[] CompatibleShapes(IReadOnlyList<int> populated,
            IReadOnlyDictionary<int, Guid> observedTypes, IReadOnlyDictionary<Guid, DocumentType> types)
        {
            // Сначала проверяем форму ключа и цели ссылок. Среди допустимых схем предпочтительны те,
            // которые объясняют больше UUID видимыми карточками.
            var compatible = CoveringShapes(populated)
                .Select(shape => (Shape: shape, Matches: MatchingReferences(shape, observedTypes, types)))
                .Where(shape => shape.Matches >= 0).ToArray();
            if (compatible.Length == 0) return [];
            var best = compatible.Max(shape => shape.Matches);
            return compatible.Where(shape => shape.Matches == best).Select(shape => shape.Shape).ToArray();
        }

        private static int MatchingReferences(Dictionary<int, HistoryField> shape, IReadOnlyDictionary<int, Guid> observedTypes,
            IReadOnlyDictionary<Guid, DocumentType> types)
        {
            var count = 0;
            foreach (var (slot, typeId) in observedTypes)
            {
                if (!shape.TryGetValue(slot, out var field) || !field.Reference) continue;
                if (field.Target is { } target && !DocumentTypeSchemaReader.IsSameOrDescendant(typeId, target, types))
                    return -1;
                count++;
            }
            return count;
        }

        public HistoryTextKind TextKind(int slot, HistoryUuidKind uuidKind, Dictionary<int, HistoryField>[] shapes)
        {
            if (uuidKind == HistoryUuidKind.Ambiguous) return HistoryTextKind.Ambiguous;
            if (!Units.Contains(slot)) return HistoryTextKind.Product;
            if (!SharedText.Contains(slot)) return HistoryTextKind.Unit;
            var roles = shapes.Select(shape => shape.GetValueOrDefault(slot)).Where(field => field.Text || field.Reference)
                .Select(field => field.Unit).Distinct().ToArray();
            if (roles.Length == 1) return roles[0] ? HistoryTextKind.Unit : HistoryTextKind.Product;
            // До подтверждения ссылки одна текстовая декларация единицы сохраняет прежний смысл.
            return LegacyTextUnits.Contains(slot) ? HistoryTextKind.Unit : HistoryTextKind.Ambiguous;
        }

        public bool IsUnitSlot(int slot, Dictionary<int, HistoryField>[] shapes) =>
            Units.Contains(slot) && (!SharedText.Contains(slot)
                || shapes.Length > 0 && shapes.All(shape => shape.GetValueOrDefault(slot).Unit));

        public bool MatchesReferenceTarget(int slot, Guid typeId, IReadOnlyDictionary<Guid, DocumentType> types) =>
            !CatalogTypes.TryGetValue(slot, out var targets)
                || targets.Any(target => DocumentTypeSchemaReader.IsSameOrDescendant(typeId, target, types));

        public HistoryUuidKind UuidKind(int slot, Guid? typeId, Dictionary<int, HistoryField>[] shapes,
            IReadOnlyDictionary<Guid, DocumentType> types)
        {
            if (Text.Contains(slot)) return HistoryUuidKind.Text;
            if (!Mixed.Contains(slot)) return HistoryUuidKind.Reference;
            if (shapes.Length == 0)
                return typeId is { } known && MatchesReferenceTarget(slot, known, types)
                    ? HistoryUuidKind.Reference : HistoryUuidKind.Ambiguous;
            var fields = shapes.Select(shape => shape.GetValueOrDefault(slot)).ToArray();
            if (fields.All(field => field.Reference)) return HistoryUuidKind.Reference;
            if (fields.All(field => field.Text)) return HistoryUuidKind.Text;
            return HistoryUuidKind.Ambiguous;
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

    internal static bool HasQualityDoc(JsonElement item, string field, string? documentSourceKey) =>
        item.TryGetProperty(field, out var value) && HasQualityValue(value, documentSourceKey);

    internal static bool HasQualityValue(JsonElement value, string? documentSourceKey = null) =>
        value.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => false,
            JsonValueKind.String => !string.IsNullOrWhiteSpace(value.GetString()),
            JsonValueKind.Object when documentSourceKey is not null =>
                value.EnumerateObject().Any(property => !property.NameEquals(documentSourceKey)),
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

internal readonly record struct MaterialMatchKeys(string Current, string Legacy)
{
    public IEnumerable<string> InPriorityOrder()
    {
        if (!IdentityKey.IsEmpty(Current)) yield return Current;
        if (Legacy != Current && !IdentityKey.IsEmpty(Legacy)) yield return Legacy;
    }
}
