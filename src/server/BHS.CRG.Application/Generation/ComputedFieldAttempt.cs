using System.Collections;

namespace BHS.CRG.Application.Generation;

// Jint может изменить объект, полученный по ссылке. В пределах одной попытки сохраняем
// содержимое коллекций при первом чтении и откатываем незавершённое вычисление целиком.
internal sealed class ComputedFieldAttempt
{
    private readonly HashSet<object> _seen = new(ReferenceEqualityComparer.Instance);
    private readonly Stack<(Func<bool> Changed, Action Restore)> _snapshots = new();

    public bool HasChanges => _snapshots.Any(snapshot => snapshot.Changed());

    public object? Read(object? value)
    {
        switch (value)
        {
            case IDictionary<string, object?> properties when _seen.Add(properties):
            {
                var previous = properties.ToArray();
                if (!properties.IsReadOnly) _snapshots.Push((() => !previous.SequenceEqual(properties, PropertyComparer), () =>
                {
                    properties.Clear();
                    foreach (var (key, item) in previous) properties.Add(key, item);
                }));
                foreach (var (_, item) in previous) Read(item);
                break;
            }
            case IDictionary dictionary when _seen.Add(dictionary):
            {
                var previous = Entries(dictionary).ToArray();
                if (!dictionary.IsReadOnly) _snapshots.Push((() => !previous.SequenceEqual(Entries(dictionary), EntryComparer), () =>
                {
                    if (!dictionary.IsFixedSize) dictionary.Clear();
                    foreach (var entry in previous) dictionary[entry.Key] = entry.Value;
                }));
                foreach (var entry in previous) Read(entry.Value);
                break;
            }
            case IList list when _seen.Add(list):
            {
                var previous = list.Cast<object?>().ToArray();
                if (!list.IsReadOnly) _snapshots.Push((() => !previous.SequenceEqual(list.Cast<object?>(), ItemComparer), () =>
                {
                    if (list.IsFixedSize)
                    {
                        for (var i = 0; i < previous.Length; i++) list[i] = previous[i];
                    }
                    else
                    {
                        list.Clear();
                        foreach (var item in previous) list.Add(item);
                    }
                }));
                foreach (var item in previous) Read(item);
                break;
            }
        }
        return value;
    }

    public void Rollback()
    {
        while (_snapshots.TryPop(out var snapshot)) snapshot.Restore();
    }

    // Object.is и деление в JavaScript различают нули с разными знаками.
    private static bool SameValue(object? left, object? right) => (left, right) switch
    {
        (double a, double b) => a.Equals(b) && double.IsNegative(a) == double.IsNegative(b),
        (float a, float b) => a.Equals(b) && float.IsNegative(a) == float.IsNegative(b),
        _ => Equals(left, right)
    };

    private static readonly IEqualityComparer<object?> ItemComparer = EqualityComparer<object?>.Create(SameValue);
    private static readonly IEqualityComparer<KeyValuePair<string, object?>> PropertyComparer =
        EqualityComparer<KeyValuePair<string, object?>>.Create((a, b) => a.Key == b.Key && SameValue(a.Value, b.Value));
    private static readonly IEqualityComparer<DictionaryEntry> EntryComparer =
        EqualityComparer<DictionaryEntry>.Create((a, b) => Equals(a.Key, b.Key) && SameValue(a.Value, b.Value));

    private static IEnumerable<DictionaryEntry> Entries(IDictionary dictionary)
    {
        foreach (DictionaryEntry entry in dictionary) yield return entry;
    }
}
