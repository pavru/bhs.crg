using System.Collections;

namespace BHS.CRG.Application.Generation;

// Jint может изменить объект, полученный по ссылке. В пределах одной попытки сохраняем
// содержимое коллекций при первом чтении и откатываем незавершённое вычисление целиком.
internal sealed class ComputedFieldAttempt
{
    private readonly HashSet<object> _seen = new(ReferenceEqualityComparer.Instance);
    private readonly Stack<(Func<bool> Changed, Action Restore)> _snapshots = new();

    public bool ReadSharedValue => _seen.Count > 0;

    public object? Read(object? value)
    {
        switch (value)
        {
            case IDictionary<string, object?> properties when _seen.Add(properties):
            {
                var previous = properties.ToArray();
                if (!properties.IsReadOnly) _snapshots.Push((() => !previous.SequenceEqual(properties), () =>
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
                if (!dictionary.IsReadOnly) _snapshots.Push((() => !previous.SequenceEqual(Entries(dictionary)), () =>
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
                if (!list.IsReadOnly) _snapshots.Push((() => !previous.SequenceEqual(list.Cast<object?>()), () =>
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

    public bool Finish(bool completed, bool keepWrites)
    {
        var changed = completed && _snapshots.Any(snapshot => snapshot.Changed());
        if (!completed || (changed && !keepWrites))
            while (_snapshots.TryPop(out var snapshot)) snapshot.Restore();
        _snapshots.Clear();
        _seen.Clear();
        return changed;
    }

    private static IEnumerable<DictionaryEntry> Entries(IDictionary dictionary)
    {
        foreach (DictionaryEntry entry in dictionary) yield return entry;
    }
}
