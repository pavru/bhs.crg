using System.Collections;

namespace BHS.CRG.Application.Generation;

// Jint может изменить объект, полученный по ссылке. В пределах одной попытки сохраняем
// содержимое коллекций при первом чтении и откатываем незавершённое вычисление целиком.
internal sealed class ComputedFieldAttempt
{
    private readonly HashSet<object> _seen = new(ReferenceEqualityComparer.Instance);
    private readonly Stack<Snapshot> _snapshots = new();

    private sealed record Snapshot(object Collection, Func<bool> Changed, Action Restore, Func<Action> Capture);

    public sealed class Replay(Func<bool> matches, Action<ComputedFieldAttempt> apply)
    {
        public bool TryApply(ComputedFieldAttempt attempt)
        {
            if (!matches()) return false;
            apply(attempt);
            return true;
        }
    }

    // Сохраняем эффекты завершённой пробы, чтобы применить их после отката
    // в том же исходном состоянии и включить в журнал следующей попытки.
    public Replay CaptureReplay()
    {
        var reads = _snapshots.ToArray();
        var writes = reads.Where(snapshot => snapshot.Changed())
            .Select(snapshot => (snapshot.Collection, Apply: snapshot.Capture())).ToArray();
        return new Replay(() => reads.All(snapshot => !snapshot.Changed()), attempt =>
        {
            foreach (var (collection, _) in writes) attempt.Read(collection);
            foreach (var (_, apply) in writes) apply();
        });
    }

    public bool HasChanges => _snapshots.Any(snapshot => snapshot.Changed());

    public bool Contains(object? value) => value is not null && _seen.Contains(value);

    public object? Read(object? value)
    {
        switch (value)
        {
            case IDictionary<string, object?> properties when _seen.Add(properties):
            {
                var previous = properties.ToArray();
                if (!properties.IsReadOnly)
                    _snapshots.Push(new(properties, () => !previous.SequenceEqual(properties, PropertyComparer),
                        () => Restore(previous), () =>
                        {
                            var current = properties.ToArray();
                            return () => Restore(current);
                        }));

                void Restore(KeyValuePair<string, object?>[] values)
                {
                    properties.Clear();
                    foreach (var (key, item) in values) properties.Add(key, item);
                }
                foreach (var (_, item) in previous) Read(item);
                break;
            }
            case IDictionary dictionary when _seen.Add(dictionary):
            {
                var previous = Entries(dictionary).ToArray();
                if (!dictionary.IsReadOnly)
                    _snapshots.Push(new(dictionary, () => !previous.SequenceEqual(Entries(dictionary), EntryComparer),
                        () => Restore(previous), () =>
                        {
                            var current = Entries(dictionary).ToArray();
                            return () => Restore(current);
                        }));

                void Restore(DictionaryEntry[] values)
                {
                    if (!dictionary.IsFixedSize) dictionary.Clear();
                    foreach (var entry in values) dictionary[entry.Key] = entry.Value;
                }
                foreach (var entry in previous) Read(entry.Value);
                break;
            }
            case IList list when _seen.Add(list):
            {
                var previous = list.Cast<object?>().ToArray();
                if (!list.IsReadOnly)
                    _snapshots.Push(new(list, () => !previous.SequenceEqual(list.Cast<object?>(), ItemComparer),
                        () => Restore(previous), () =>
                        {
                            var current = list.Cast<object?>().ToArray();
                            return () => Restore(current);
                        }));

                void Restore(object?[] values)
                {
                    if (list.IsFixedSize)
                    {
                        for (var i = 0; i < values.Length; i++) list[i] = values[i];
                    }
                    else
                    {
                        list.Clear();
                        foreach (var item in values) list.Add(item);
                    }
                }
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
    internal static bool SameValue(object? left, object? right) => (left, right) switch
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
