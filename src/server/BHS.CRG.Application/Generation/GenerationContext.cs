using System.Text.Json;

namespace BHS.CRG.Application.Generation;

/// <summary>
/// Полный контекст данных для рендеринга шаблона.
/// Собирается EntityResolver-ом из реквизитов + pluginData.
/// </summary>
public class GenerationContext
{
    private readonly Dictionary<string, object?> _data;
    private readonly Dictionary<string, Guid?> _tabularBindingTypes;
    private readonly List<ResolutionDiagnostic> _sourceDiagnostics = [];
    // Исходное написание ключа реквизита. Null означает значение из внешнего источника.
    private readonly Dictionary<string, string?> _requisiteKeys;

    public GenerationContext(IEnumerable<string>? schemaKeys = null)
        : this(CreateFieldKeyComparer(schemaKeys)) { }

    private static IEqualityComparer<string> CreateFieldKeyComparer(IEnumerable<string>? schemaKeys) =>
        schemaKeys is null ? StringComparer.Ordinal : new SchemaKeyComparer(schemaKeys);

    private GenerationContext(IEqualityComparer<string> comparer)
    {
        _data = new(comparer);
        _tabularBindingTypes = new(comparer);
        _requisiteKeys = new(comparer);
    }

    public void Set(string key, object? value) => _data[key] = value;

    public IReadOnlyDictionary<string, object?> Data => _data;

    internal IEqualityComparer<string> FieldKeyComparer => _data.Comparer;

    internal bool IsExternalField(string key) => _requisiteKeys.TryGetValue(key, out var requisiteKey) && requisiteKey is null;

    internal string? RequisiteKey(string key) => _requisiteKeys.GetValueOrDefault(key);

    internal IReadOnlyList<ResolutionDiagnostic> SourceDiagnostics => _sourceDiagnostics;

    public void AddSourceDiagnostic(ResolutionDiagnostic diagnostic) => _sourceDiagnostics.Add(diagnostic);

    /// <summary>Типы строк привязанных наборов. Эти сведения не входят в данные шаблона.</summary>
    public IReadOnlyDictionary<string, Guid?> TabularBindingTypes => _tabularBindingTypes;

    public void SetScalarBinding(string key, object? value) => SetExternalValue(key, value);

    public void SetExternalValue(string key, object? value)
    {
        Set(key, value);
        _tabularBindingTypes.Remove(key);
        _requisiteKeys[key] = null;
    }

    public void SetTabularBinding(string key, JsonElement value, Guid? rowTypeId)
    {
        Set(key, value);
        _tabularBindingTypes[key] = rowTypeId;
        _requisiteKeys[key] = null;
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
        var copy = new GenerationContext(_data.Comparer) { QualityReferenceKey = QualityReferenceKey };
        foreach (var (k, v) in _data) copy._data[k] = v;
        foreach (var (k, v) in _tabularBindingTypes) copy._tabularBindingTypes[k] = v;
        foreach (var (k, v) in _requisiteKeys) copy._requisiteKeys[k] = v;
        copy._sourceDiagnostics.AddRange(_sourceDiagnostics);
        copy.Set(key, value);
        copy._tabularBindingTypes.Remove(key);
        copy._requisiteKeys.Remove(key);
        return copy;
    }

    public static GenerationContext FromJson(JsonDocument requisites, JsonDocument pluginData,
        IEnumerable<string>? schemaKeys = null)
    {
        var ctx = FromRequisites(requisites.RootElement, CreateFieldKeyComparer(schemaKeys));
        foreach (var prop in pluginData.RootElement.EnumerateObject())
            ctx.SetExternalValue(prop.Name, prop.Value.Clone());
        return ctx;
    }

    internal static GenerationContext FromRequisites(JsonElement requisites, IEqualityComparer<string> comparer)
    {
        var ctx = new GenerationContext(comparer);
        foreach (var prop in requisites.EnumerateObject())
        {
            ctx.Set(prop.Name, prop.Value.Clone());
            // Словарь контекста сохраняет первое написание ключа, а значение берёт из последнего.
            ctx._requisiteKeys[prop.Name] = prop.Name;
        }

        return ctx;
    }

    // Прежнее написание остаётся псевдонимом для одиночного ключа. Если схема объявляет
    // оба написания, они независимы во всех слоях данных, включая данные плагина.
    internal sealed class SchemaKeyComparer(IEnumerable<string> schemaKeys) : IEqualityComparer<string>
    {
        private readonly HashSet<string> _distinctKeys = schemaKeys.GroupBy(key => key, StringComparer.OrdinalIgnoreCase)
            .Where(keys => keys.Skip(1).Any()).Select(keys => keys.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);

        public bool Equals(string? left, string? right) => StringComparer.OrdinalIgnoreCase.Equals(left, right)
            && (left is null || !_distinctKeys.Contains(left) || StringComparer.Ordinal.Equals(left, right));

        public int GetHashCode(string key) => StringComparer.OrdinalIgnoreCase.GetHashCode(key);

        internal bool HasSameCaseRules(SchemaKeyComparer other) => _distinctKeys.SetEquals(other._distinctKeys);

        internal bool AllowsCaseAlias(string key) => !_distinctKeys.Contains(key);
    }
}
