using System.Text.Json;
using BHS.CRG.Application.Schema;

namespace BHS.CRG.Application.Generation;

public enum DiagnosticSeverity { Warning, Error }

/// <summary>
/// Коды предупреждений о совпадении значения источника с АРХИВНОЙ записью (issue #1185). По ним
/// экран «Проверка связок» отличает «есть в архиве» от «не найдено»: чинятся они по-разному.
/// </summary>
public static class ArchivedRefCodes
{
    /// <summary>Ссылка на архивную запись оставлена: она уже стояла либо это генерация документа.</summary>
    public const string Kept = "archived-ref";

    /// <summary>Ссылка не подставлена: новой ссылки на архивную запись сохранение не создаёт.</summary>
    public const string Skipped = "archived-ref-skipped";
}

/// <summary>
/// Одна проблема, найденная при проверке разрешения ссылок контекста генерации.
/// <paramref name="Code"/> различает вид (issue #332): "leftover-ref" — висячая ссылка (цель удалена),
/// "ref-depth-limit" — ссылка цела, но резолвер до неё не дошёл (issue #723), "missing-required" —
/// незаполненное обязательное. Фронт по нему рисует разные индикаторы.
/// </summary>
public record ResolutionDiagnostic(DiagnosticSeverity Severity, string Path, string Message, string Code = "")
{
    public ResolutionDiagnosticField? Field { get; init; }

    public static ResolutionDiagnostic MalformedCatalogData(string path, Guid? sourceId) =>
        new(DiagnosticSeverity.Error, path,
            $"В записи каталога{(sourceId is { } id ? $" (id {id})" : "")} некорректный формат реквизитов.",
            RefUnresolved.InvalidSourceData);
}

/// <summary>Ключ поля схемы, признак внешнего значения и путь к исходному значению реквизита.</summary>
public sealed record ResolutionDiagnosticField(string? Key, bool IsExternal, string? RequisitePath = null)
{
    internal ResolutionDiagnosticField ForResolvedPath(string path, int contextKeyLength)
        => RequisitePath is { } root ? this with { RequisitePath = root + path[contextKeyLength..] } : this;
}

/// <summary>
/// Исключение, прерывающее генерацию при наличии ошибок разрешения ссылок.
/// </summary>
public class ResolutionValidationException(IReadOnlyList<ResolutionDiagnostic> diagnostics)
    : Exception("Обнаружены ошибки разрешения ссылок перед генерацией")
{
    public IReadOnlyList<ResolutionDiagnostic> Diagnostics { get; } = diagnostics;
}

/// <summary>
/// Сканирует уже разрешённый контекст и находит оставшиеся неразрешёнными $ref-объекты
/// (например, ссылку на удалённую запись каталога или экземпляр) — это ошибки.
/// </summary>
public static class ResolutionScanner
{
    public static void ScanLeftoverRefs(GenerationContext ctx, List<ResolutionDiagnostic> diagnostics,
        Func<string, ResolutionDiagnosticField>? describeField = null)
    {
        diagnostics.AddRange(ctx.SourceDiagnostics);
        foreach (var (key, value) in ctx.Data)
            if (value is JsonElement el)
                Walk(key, el, diagnostics, describeField?.Invoke(key), key.Length);
    }

    /// <summary>
    /// Обязательные поля, оставшиеся пустыми ПОСЛЕ полного резолва (реквизиты + привязки + база +
    /// дефолты) — ошибки генерации (issue #296, фаза 0b). Обязательность = инвариант генерации, а не
    /// сохранения: черновик хранится неполным (можно заполнить позже/привязать), но выпустить PDF с
    /// пустым обязательным нельзя.
    /// </summary>
    public static void ScanMissingRequired(
        GenerationContext ctx, IReadOnlyList<SchemaFieldInfo> effectiveFields, List<ResolutionDiagnostic> diagnostics)
    {
        // Само правило — в RequiredFields (issue #957): генерация здесь ПЕРВЫЙ его потребитель, а
        // переход модуля этапа 2 позовёт ту же функцию, а не напишет вторую.
        foreach (var f in RequiredFields.Missing(effectiveFields, key => ctx.Data.GetValueOrDefault(key)))
            diagnostics.Add(new ResolutionDiagnostic(DiagnosticSeverity.Error, f.Key,
                $"Обязательное поле «{f.Title ?? f.Key}» не заполнено.", "missing-required"));
    }

    private static void Walk(string path, JsonElement el, List<ResolutionDiagnostic> diagnostics,
        ResolutionDiagnosticField? field, int contextKeyLength)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.Object:
                if (el.TryGetProperty("$ref", out var refProp))
                {
                    var kind = refProp.ValueKind == JsonValueKind.String ? refProp.GetString() : null;
                    var idKey = kind is "document" or "instance" ? "instanceId" : "entryId";
                    var target = el.TryGetProperty(idKey, out var targetProp) && targetProp.ValueKind == JsonValueKind.String
                        ? targetProp.GetString() : null;
                    if (kind is "document" or "instance" && !Guid.TryParse(target, out _))
                    {
                        diagnostics.Add(new ResolutionDiagnostic(DiagnosticSeverity.Error, path,
                            "Ссылка на документ содержит некорректный идентификатор.", "leftover-ref"));
                        return;
                    }
                    var kindHuman = kind switch
                    {
                        "document" or "instance" => "документ",
                        "catalog" => "запись каталога",
                        _ => $"объект типа «{kind}»",
                    };
                    var id = target is null ? "" : $" (id {target})";
                    // Резолвер помечает СВОЙ отказ (issue #723, #733). Без пометки причина одна — цели
                    // нет; с пометкой цель, скорее всего, на месте, и звать человека её искать — враньё.
                    var reason = el.TryGetProperty(RefUnresolved.Key, out var why) && why.ValueKind == JsonValueKind.String
                        ? why.GetString() : null;
                    diagnostics.Add(reason switch
                    {
                        RefUnresolved.DepthLimit => new ResolutionDiagnostic(DiagnosticSeverity.Error, path,
                            $"Ссылка на {kindHuman}{id} не развёрнута — исчерпан предел длины цепочки ссылок. " +
                            "Целевая запись при этом может существовать: укоротите цепочку либо поднимите предел.",
                            "ref-depth-limit"),
                        RefUnresolved.InvalidSourceData when kind == "catalog" =>
                            ResolutionDiagnostic.MalformedCatalogData(path, ReadCatalogSource(el, target))
                                with { Field = field?.ForResolvedPath(path, contextKeyLength) },
                        RefUnresolved.InvalidSourceData => new ResolutionDiagnostic(DiagnosticSeverity.Error, path,
                            $"В документе-источнике{id} некорректный формат реквизитов.", RefUnresolved.InvalidSourceData)
                            { Field = field?.ForResolvedPath(path, contextKeyLength) },
                        // Не ошибка, а незаконченная работа: документ-источник на месте, поле в нём
                        // ещё не заполнили. Связать «как в АОСР» и заполнить АОСР потом — нормальный
                        // порядок, и выпуск документа он блокировать не должен (issue #762).
                        RefUnresolved.SourceFieldEmpty => new ResolutionDiagnostic(DiagnosticSeverity.Warning, path,
                            $"Значение берётся из другого документа{id}, а нужное поле в нём пока не "
                            + "заполнено — здесь останется пусто. Заполните поле в документе-источнике "
                            + "либо укажите значение вручную.",
                            "source-field-empty"),
                        RefUnresolved.QualityOutOfScope => new ResolutionDiagnostic(DiagnosticSeverity.Error, path,
                            $"Ссылка на {kindHuman}{id} не развёрнута — это документ качества вне области " +
                            "видимости комплекта. Запись существует: поднимите её на общий уровень " +
                            "(стройка или система) либо ссылайтесь на документ качества своей ветки.",
                            "quality-out-of-scope"),
                        _ => new ResolutionDiagnostic(DiagnosticSeverity.Error, path,
                            $"Ссылка на {kindHuman}{id} не разрешена — целевая запись не найдена или удалена.",
                            "leftover-ref"),
                    });
                    return; // глубже не идём — внутренность ссылки не данные
                }
                foreach (var p in el.EnumerateObject())
                    Walk($"{path}.{p.Name}", p.Value, diagnostics, field, contextKeyLength);
                break;

            case JsonValueKind.Array:
                var i = 0;
                foreach (var item in el.EnumerateArray())
                    Walk($"{path}[{i++}]", item, diagnostics, field, contextKeyLength);
                break;
        }
    }

    private static Guid? ReadCatalogSource(JsonElement reference, string? target) =>
        reference.TryGetProperty(RefUnresolved.InvalidCatalogSourceKey, out var source)
        && source.ValueKind == JsonValueKind.String && Guid.TryParse(source.GetString(), out var id) ? id
        : Guid.TryParse(target, out var selected) ? selected : null;
}
