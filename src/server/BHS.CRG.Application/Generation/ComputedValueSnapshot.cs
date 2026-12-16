using System.Collections;

namespace BHS.CRG.Application.Generation;

// Снимок хранит содержимое до записи и связи внутри результата.
internal sealed class ComputedValueSnapshot
{
    private enum Kind { Object, Array, Reference, SharedObject, Key, Scalar, End }
    private readonly record struct Entry(Kind Kind, object? Value = null);
    private sealed record SharedReference(object Instance, ComputedObjectOrigins.Origin? Origin)
    {
        public bool Matches(SharedReference candidate) => ReferenceEquals(Instance, candidate.Instance)
            || (Origin is not null && Origin == candidate.Origin);
    }
    private readonly List<Entry> _entries = [];

    private ComputedValueSnapshot(object value, Func<object?, bool> isShared, ComputedObjectOrigins origins,
        bool compareSharedContents)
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
            if (isShared(item))
            {
                _entries.Add(new(Kind.SharedObject, new SharedReference(item, origins.Find(item))));
                if (!compareSharedContents) return;
            }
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

    public static ComputedValueSnapshot? Capture(object? value, Func<object?, bool> isShared,
        ComputedObjectOrigins origins, bool compareSharedContents = true) =>
        value is IDictionary<string, object?> or IDictionary or IList
            ? new(value, isShared, origins, compareSharedContents)
            : null;

    public bool Matches(ComputedValueSnapshot? candidate) =>
        candidate is not null && _entries.SequenceEqual(candidate._entries, Comparer);

    private static readonly IEqualityComparer<Entry> Comparer = EqualityComparer<Entry>.Create(
        (a, b) => a.Kind == b.Kind && (a.Kind == Kind.SharedObject
            ? ((SharedReference)a.Value!).Matches((SharedReference)b.Value!)
            : ComputedFieldAttempt.SameValue(a.Value, b.Value)));
}
