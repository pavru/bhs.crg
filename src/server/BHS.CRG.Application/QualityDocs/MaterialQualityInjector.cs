using System.Text.Json;
using BHS.CRG.Application.Generation;
using BHS.CRG.Domain.Catalog;

namespace BHS.CRG.Application.QualityDocs;

public readonly record struct MaterialCertificateMatch(Guid DocumentId, CatalogScope Scope);

public readonly record struct MaterialReferenceContext(
    MaterialKeySchema Schema, Guid? DeclaredType, string? ReferenceMarker);

/// <summary>
/// Подмешивание документа качества в строки материалов контекста генерации — чистое ядро
/// <c>QualityLinkResolver</c>: связки и реквизиты сертификатов ищет он, а по данным ходит эта часть.
///
/// Обход РЕКУРСИВНЫЙ (issue #648). Прежний проходил только по ключам верхнего уровня, значение
/// которых само является массивом, и inline-ветка union «массив ИЛИ ссылка на реестр» (#320)
/// выпадала: в АОСР материалы лежат в <c>Материалы.Материалы</c>, то есть внутри составной
/// обёртки, — заведённая связка в PDF не попадала вовсе.
///
/// Совпадение ищем по составному ключу идентичности (issue #582) у КАЖДОГО встреченного объекта,
/// а не только у элементов массива: одиночное составное поле материального типа — тот же материал,
/// просто в единственном числе.
///
/// Обход НЕ ограничен схемой — в отличие от <c>QualityLinkScanner</c>, и это намеренно. Сканер
/// высказывает человеку претензию, поэтому обязан молчать там, где не уверен; подмешивание же лишь
/// подставляет то, что человек уже связал своими руками, и цена ошибок здесь обратная: пропустить
/// материал значит потерять сертификат в PDF. Пропуском грозили бы пути, которых схема не описывает
/// (данные плагина, привязка набора на переименованное поле). Защитой служит сам ключ: он составной
/// и обязан совпасть целиком, включая пустые слоты, — у постороннего объекта нет тех же полей.
/// </summary>
public static class MaterialQualityInjector
{
    /// <param name="value">Значение ключа контекста генерации.</param>
    /// <param name="identityFields">Поля идентичности материала, в порядке компонентов ключа.</param>
    /// <param name="targetField">Ключ поля, в которое кладётся документ качества.</param>
    /// <param name="byKey">Ключ материала → идентификатор документа (уже с учётом приоритета scope).</param>
    /// <param name="reqByDoc">Реквизиты документов качества по идентификатору.</param>
    /// <param name="injected">Значение с подмешанными документами; исходное, если ничего не совпало.</param>
    /// <returns>Изменилось ли значение — вызывающий не переписывает контекст зря.</returns>
    public static bool TryInject(
        JsonElement value,
        string[] identityFields,
        string targetField,
        IReadOnlyDictionary<string, Guid> byKey,
        IReadOnlyDictionary<Guid, JsonElement> reqByDoc,
        out JsonElement injected)
    {
        injected = Walk(value, targetField, Match, null, null, null, 0, out var changed);
        return changed;

        JsonElement? Match(JsonElement row, Guid? type)
        {
            if (MaterialIdentity.HasQualityDoc(row, targetField)) return null;
            var key = MaterialIdentity.KeyOf(row, identityFields);
            return !IdentityKey.IsEmpty(key) && byKey.TryGetValue(key, out var id)
                && reqByDoc.TryGetValue(id, out var data) ? data : null;
        }
    }

    public static bool TryInjectExact(JsonElement value, string[] identityFields, string targetField,
        IReadOnlyDictionary<string, MaterialCertificateMatch> byKey, Func<Guid, JsonElement?> certificate,
        MaterialReferenceContext references, out JsonElement injected)
    {
        var marker = references.ReferenceMarker;
        var inlineTypeKey = marker is null ? null : RefProvenance.InlineTypeKey(marker);
        var documentSourceKey = marker is null ? null : RefProvenance.DocumentSourceKey(marker);
        injected = Walk(value, targetField, Match, references.Schema, references.DeclaredType, inlineTypeKey, 0, out var changed);
        return changed;

        JsonElement? Match(JsonElement row, Guid? type)
        {
            if (MaterialIdentity.HasQualityDoc(row, targetField, documentSourceKey)) return null;
            var keys = MaterialIdentity.MatchKeysOf(row, identityFields, references.Schema.ReferenceFields(type), marker);
            MaterialCertificateMatch? winner = null;
            foreach (var key in keys.InPriorityOrder())
                if (byKey.TryGetValue(key, out var match) && (winner is null || match.Scope < winner.Value.Scope))
                    winner = match;
            return winner is { } selected ? certificate(selected.DocumentId) : null;
        }
    }

    private static JsonElement Walk(
        JsonElement value, string targetField, Func<JsonElement, Guid?, JsonElement?> match,
        MaterialKeySchema? schema, Guid? declaredType, string? inlineTypeKey,
        int depth, out bool changed)
    {
        changed = false;
        if (depth >= MaterialKeySchema.MaxDepth) return value;

        switch (value.ValueKind)
        {
            case JsonValueKind.Array:
            {
                var items = new List<JsonElement>();
                foreach (var item in value.EnumerateArray())
                {
                    items.Add(Walk(item, targetField, match, schema, declaredType, inlineTypeKey, depth + 1, out var itemChanged));
                    changed |= itemChanged;
                }
                return changed ? JsonSerializer.SerializeToElement(items) : value;
            }

            case JsonValueKind.Object:
            {
                var type = schema?.TypeOf(value, declaredType) ?? schema?.MappedTypeOf(value, inlineTypeKey);
                // Сначала вглубь, потом сопоставление: подмешанные реквизиты сертификата — уже
                // результат, и обходить их как данные материала незачем.
                var props = new Dictionary<string, JsonElement>();
                foreach (var p in value.EnumerateObject())
                {
                    // Внутрь уже стоящего документа качества не идём: его реквизиты — не данные
                    // материала, и искать в них материалы значит подмешивать сертификат в сертификат.
                    if (p.Name == targetField) { props[p.Name] = p.Value.Clone(); continue; }
                    props[p.Name] = Walk(p.Value, targetField, match, schema, schema?.FieldType(type, p.Name),
                        inlineTypeKey, depth + 1, out var propChanged);
                    changed |= propChanged;
                }

                if (match(value, type) is { } reqs)
                {
                    props[targetField] = reqs;
                    changed = true;
                }

                return changed ? JsonSerializer.SerializeToElement(props) : value;
            }

            default:
                return value;
        }
    }
}
