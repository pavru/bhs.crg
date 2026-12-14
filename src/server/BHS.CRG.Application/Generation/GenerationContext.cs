using System.Text.Json;

namespace BHS.CRG.Application.Generation;

/// <summary>
/// Полный контекст данных для рендеринга шаблона.
/// Собирается EntityResolver-ом из реквизитов + pluginData.
/// </summary>
public class GenerationContext
{
    private readonly Dictionary<string, object?> _data = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Guid?> _tabularBindingTypes = new(StringComparer.OrdinalIgnoreCase);

    public void Set(string key, object? value) => _data[key] = value;

    public IReadOnlyDictionary<string, object?> Data => _data;

    /// <summary>Фактические типы строк привязанных наборов. Эти сведения не входят в данные шаблона.</summary>
    public IReadOnlyDictionary<string, Guid?> TabularBindingTypes => _tabularBindingTypes;

    public void SetScalarBinding(string key, object value)
    {
        Set(key, value);
        _tabularBindingTypes.Remove(key);
    }

    public void SetTabularBinding(string key, JsonElement value, Guid? rowTypeId)
    {
        Set(key, value);
        _tabularBindingTypes[key] = rowTypeId;
    }

    /// <summary>Временный маркер ID ссылок в процессе сборки контекста.</summary>
    public string? QualityReferenceKey { get; set; }

    /// <summary>
    /// Копия контекста с одним заменённым ключом. Значения не копируются — их никто не меняет; копия
    /// нужна, чтобы запрос одного шаблона не видел <c>params</c> следующего (запросы держат контекст
    /// ссылкой и могут быть собраны все до компиляции первого).
    /// </summary>
    public GenerationContext With(string key, object? value)
    {
        var copy = new GenerationContext();
        foreach (var (k, v) in _data) copy._data[k] = v;
        foreach (var (k, v) in _tabularBindingTypes)
            if (!StringComparer.OrdinalIgnoreCase.Equals(k, key)) copy._tabularBindingTypes[k] = v;
        copy._data[key] = value;
        return copy;
    }

    public static GenerationContext FromJson(JsonDocument requisites, JsonDocument pluginData) =>
        FromJson(requisites.RootElement, pluginData.RootElement);

    internal static GenerationContext FromJson(JsonElement requisites, JsonElement pluginData)
    {
        var ctx = new GenerationContext();

        if (requisites.ValueKind == JsonValueKind.Object)
            foreach (var prop in requisites.EnumerateObject())
                ctx.Set(prop.Name, prop.Value.Clone());

        if (pluginData.ValueKind == JsonValueKind.Object)
            foreach (var prop in pluginData.EnumerateObject())
                ctx.Set(prop.Name, prop.Value.Clone());

        return ctx;
    }
}
