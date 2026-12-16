using System.Collections;
using System.Runtime.CompilerServices;

namespace BHS.CRG.Application.Generation;

// Повторная проба того же поля создаёт новый CLR-объект. У свежих частей
// результата запоминаем поле и путь, а у прочитанных объектов сохраняем их источник.
internal sealed class ComputedObjectOrigins
{
    internal sealed record Path(Path? Parent, object Key, bool IsIndex);
    internal sealed record Origin(string Field, Path? Member)
    {
        internal bool Published { get; set; }

        internal bool Matches(Origin? other) => !Published && other is { Published: false }
            && Field == other.Field && Member == other.Member;
    }

    private readonly ConditionalWeakTable<object, Origin> _origins = new();

    internal Origin? Find(object value) => _origins.TryGetValue(value, out var origin) ? origin : null;

    // Запись может сделать пробный объект доступным через опубликованный реквизит.
    // Уже доступный экземпляр сохраняет собственную идентичность.
    internal void Publish(object? value)
    {
        if (value is not (IDictionary<string, object?> or IDictionary or IList)) return;
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        Visit(value);

        void Visit(object? item)
        {
            if (item is null || !seen.Add(item)) return;
            if (_origins.TryGetValue(item, out var origin)) origin.Published = true;
            switch (item)
            {
                case IDictionary<string, object?> properties:
                    foreach (var child in properties.Values) Visit(child);
                    break;
                case IDictionary dictionary:
                    foreach (DictionaryEntry entry in dictionary) Visit(entry.Value);
                    break;
                case IList list:
                    foreach (var child in list) Visit(child);
                    break;
            }
        }
    }

    internal void Remember(string field, object? value, Func<object?, bool> wasRead)
    {
        if (value is not (IDictionary<string, object?> or IDictionary or IList) || wasRead(value)) return;
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        Visit(value, path: null);

        void Visit(object? item, Path? path)
        {
            if (item is not (IDictionary<string, object?> or IDictionary or IList)
                || wasRead(item) || !seen.Add(item)) return;

            _origins.TryAdd(item, new Origin(field, path));
            switch (item)
            {
                case IDictionary<string, object?> properties:
                    foreach (var (key, child) in properties) Visit(child, new Path(path, key, IsIndex: false));
                    break;
                case IDictionary dictionary:
                    foreach (DictionaryEntry entry in dictionary)
                        Visit(entry.Value, new Path(path, entry.Key, IsIndex: false));
                    break;
                case IList list:
                    for (var index = 0; index < list.Count; index++)
                        Visit(list[index], new Path(path, index, IsIndex: true));
                    break;
            }
        }
    }
}
