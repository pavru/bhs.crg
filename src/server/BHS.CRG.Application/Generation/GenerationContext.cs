using System.Text.Json;

namespace BHS.CRG.Application.Generation;

/// <summary>
/// Полный контекст данных для рендеринга шаблона.
/// Собирается EntityResolver-ом из реквизитов + pluginData.
/// </summary>
public class GenerationContext
{
    private readonly Dictionary<string, object?> _data;

    public GenerationContext(IEnumerable<string>? schemaKeys = null)
        : this(schemaKeys is null ? StringComparer.Ordinal : new SchemaKeyComparer(schemaKeys)) { }

    private GenerationContext(IEqualityComparer<string> comparer) => _data = new(comparer);

    public void Set(string key, object? value) => _data[key] = value;

    public IReadOnlyDictionary<string, object?> Data => _data;

    /// <summary>
    /// Копия контекста с одним заменённым ключом. Значения не копируются — их никто не меняет; копия
    /// нужна, чтобы запрос одного шаблона не видел <c>params</c> следующего (запросы держат контекст
    /// ссылкой и могут быть собраны все до компиляции первого).
    /// </summary>
    public GenerationContext With(string key, object? value)
    {
        var copy = new GenerationContext(_data.Comparer);
        foreach (var (k, v) in _data) copy._data[k] = v;
        copy._data[key] = value;
        return copy;
    }

    public static GenerationContext FromJson(JsonDocument requisites, JsonDocument pluginData,
        IEnumerable<string>? schemaKeys = null)
    {
        var ctx = new GenerationContext(schemaKeys);

        foreach (var prop in requisites.RootElement.EnumerateObject())
            ctx.Set(prop.Name, prop.Value.Clone());

        foreach (var prop in pluginData.RootElement.EnumerateObject())
            ctx.Set(prop.Name, prop.Value.Clone());

        return ctx;
    }

    // Прежнее написание остаётся псевдонимом для одиночного ключа. Если схема объявляет
    // оба написания, они независимы во всех слоях данных, включая данные плагина.
    private sealed class SchemaKeyComparer(IEnumerable<string> schemaKeys) : IEqualityComparer<string>
    {
        private readonly HashSet<string> _distinctKeys = schemaKeys.GroupBy(key => key, StringComparer.OrdinalIgnoreCase)
            .Where(keys => keys.Skip(1).Any()).Select(keys => keys.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);

        public bool Equals(string? left, string? right) => StringComparer.OrdinalIgnoreCase.Equals(left, right)
            && (left is null || !_distinctKeys.Contains(left) || StringComparer.Ordinal.Equals(left, right));

        public int GetHashCode(string key) => StringComparer.OrdinalIgnoreCase.GetHashCode(key);
    }
}
