using System.Collections;

namespace BHS.CRG.Application.Generation;

// Снимок хранит содержимое до записи и связи внутри результата.
internal sealed class ComputedValueSnapshot
{
    private enum Kind { Object, Array, Reference, Key, Scalar, End }
    private readonly record struct Entry(Kind Kind, object? Value = null);
    private readonly List<Entry> _entries = [];

    private ComputedValueSnapshot(object value)
    {
        var seen = new Dictionary<object, int>(ReferenceEqualityComparer.Instance);
        Visit(value);

        void Visit(object? item)
        {
            if (item is not (IDictionary<string, object?> or IDictionary or IList))
            {
                _entries.Add(new(Kind.Scalar, item));
                return;
            }
            if (seen.TryGetValue(item, out var index))
            {
                _entries.Add(new(Kind.Reference, index));
                return;
            }
            seen.Add(item, seen.Count);
            switch (item)
            {
                case IDictionary<string, object?> properties:
                    _entries.Add(new(Kind.Object));
                    foreach (var (key, property) in properties) AddProperty(key, property);
                    break;
                case IDictionary dictionary:
                    _entries.Add(new(Kind.Object));
                    foreach (DictionaryEntry entry in dictionary) AddProperty(entry.Key, entry.Value);
                    break;
                case IList list:
                    _entries.Add(new(Kind.Array));
                    foreach (var element in list) Visit(element);
                    break;
            }
            _entries.Add(new(Kind.End));
        }

        void AddProperty(object key, object? value)
        {
            _entries.Add(new(Kind.Key, key));
            Visit(value);
        }
    }

    public static ComputedValueSnapshot? Capture(object? value) =>
        value is IDictionary<string, object?> or IDictionary or IList ? new(value) : null;

    public bool Matches(object? value) => Capture(value) is { } candidate
        && _entries.SequenceEqual(candidate._entries, Comparer);

    private static readonly IEqualityComparer<Entry> Comparer = EqualityComparer<Entry>.Create(
        (a, b) => a.Kind == b.Kind && ComputedFieldAttempt.SameValue(a.Value, b.Value));
}
