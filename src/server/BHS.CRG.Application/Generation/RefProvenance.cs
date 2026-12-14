using System.Text.Json;
using BHS.CRG.Application.QualityDocs;

namespace BHS.CRG.Application.Generation;

/// <summary>
/// Откуда взялся развёрнутый объект (issues #594, #595).
///
/// Резолвер разворачивает ссылку в данные и идентификатор источника при этом теряется: карточка
/// организации в трёх местах документа выглядит как три одинаковых объекта, а не как одна
/// организация, упомянутая трижды. Для генерации PDF это безразлично — шаблону нужны значения, —
/// а внешнему читателю нет: без идентификатора ни свернуть повторы, ни проверить тождество.
///
/// Ключи проставляются ТОЛЬКО по явной просьбе (<c>keepRefProvenance</c>), поэтому в data.json
/// шаблона и в сохранённых данных их по-прежнему нет.
/// </summary>
public static class RefProvenance
{
    /// <summary>Идентификатор записи каталога, развёрнутой на этом месте.</summary>
    public const string EntryIdKey = "_entryId";

    /// <summary>Идентификатор документа, развёрнутого на этом месте.</summary>
    public const string InstanceIdKey = "_instanceId";

    /// <summary>Оставляет адреса для диагностики, убирая их из данных шаблона и расчётных полей.</summary>
    internal static IReadOnlyDictionary<string, Guid> Clear(GenerationContext context)
    {
        var addresses = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var (key, value) in context.Data.ToArray())
            if (value is JsonElement element && WithoutProvenance(element, key, context.QualityReferenceKey, addresses) is { } cleaned)
                context.Set(key, cleaned);
        context.QualityReferenceKey = null;
        return addresses;
    }

    private static JsonElement? WithoutProvenance(JsonElement element, string path, string? marker,
        Dictionary<string, Guid> addresses)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (MaterialIdentity.ReferenceOf(element, marker) is { } entry) addresses[path] = entry;
            var changed = false;
            var properties = new Dictionary<string, JsonElement>();
            foreach (var property in element.EnumerateObject())
            {
                if (property.Name == marker) { changed = true; continue; }
                var nested = WithoutProvenance(property.Value, $"{path}.{property.Name}", marker, addresses);
                changed |= nested.HasValue;
                properties[property.Name] = nested ?? property.Value;
            }
            return changed ? JsonSerializer.SerializeToElement(properties) : null;
        }
        if (element.ValueKind != JsonValueKind.Array) return null;
        var items = element.EnumerateArray()
            .Select((value, i) => (Value: value, Cleaned: WithoutProvenance(value, $"{path}[{i}]", marker, addresses))).ToArray();
        return items.Any(item => item.Cleaned.HasValue)
            ? JsonSerializer.SerializeToElement(items.Select(item => item.Cleaned ?? item.Value)) : null;
    }
}

/// <summary>
/// Почему ссылка осталась неразвёрнутой (issue #723). Сканеру нельзя выдавать одну причину за
/// другую: «цель удалена» и «резолвер сам не пошёл дальше» требуют от человека противоположных
/// действий, а внешне сырой <c>$ref</c> в обоих случаях один и тот же.
///
/// Пометку ставит резолвер в момент отказа; отсутствие пометки означает «цель не нашлась».
/// </summary>
public static class RefUnresolved
{
    /// <summary>Ключ пометки на самом $ref-узле.</summary>
    public const string Key = "$unresolved";

    /// <summary>Резолвер упёрся в предел глубины и оставил ссылку как есть.</summary>
    public const string DepthLimit = "depth-limit";

    /// <summary>
    /// Цель — документ качества, живой, но вне области видимости документа-владельца (issue #733).
    /// Отдельная причина по той же логике, что и предел глубины: искать запись человеку незачем —
    /// она на месте, — и чинится это перемещением документа качества выше по оси, а не поиском.
    /// </summary>
    public const string QualityOutOfScope = "quality-out-of-scope";

    /// <summary>
    /// Документ-источник найден, но поля с таким ключом в его реквизитах нет (issue #762).
    ///
    /// Отдельная причина по той же логике, что предел глубины и документ качества вне области: искать
    /// человеку нечего — документ на месте, — и чинится это заполнением поля, а не поиском пропажи.
    /// Случай самый частый из всех: связать поле «как в АОСР» и заполнить АОСР потом — нормальный
    /// порядок работы, а не поломка.
    /// </summary>
    public const string SourceFieldEmpty = "source-field-empty";
}
