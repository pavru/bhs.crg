using System.Collections;

namespace BHS.CRG.Application.Generation;

// Jint может изменить объект, полученный по ссылке. В пределах одной попытки сохраняем
// содержимое коллекций при первом чтении и откатываем незавершённое вычисление целиком.
internal sealed class ComputedFieldAttempt
{
    private readonly HashSet<object> _seen = new(ReferenceEqualityComparer.Instance);
    private readonly Stack<Snapshot> _snapshots = new();

    private sealed record Snapshot(object Collection, Func<bool> Changed, Action Restore, Func<Action> Capture,
        Func<Change[]> Changes);

    private enum ChangeKind { Set, Remove, Reorder }
    private readonly record struct Change(ChangeKind Kind, object Key, object? Value = null);

    public sealed class Effects
    {
        private readonly Dictionary<object, Change[]> _collections = new(ReferenceEqualityComparer.Instance);

        internal Effects(ComputedFieldAttempt attempt)
        {
            foreach (var snapshot in attempt._snapshots)
                if (snapshot.Changed()) _collections.Add(snapshot.Collection, snapshot.Changes());
        }

        public bool Matches(Effects candidate) => _collections.Count == candidate._collections.Count
            && _collections.All(entry => candidate._collections.TryGetValue(entry.Key, out var changes)
                && entry.Value.SequenceEqual(changes, ChangeComparer));
    }

    public Effects CaptureEffects() => new(this);

    // Сравниваем только изменённые позиции. Соседние свойства не входят в эффект формулы.
    private static Change[] PropertyChanges<TKey>(IEnumerable<KeyValuePair<TKey, object?>> before,
        IEnumerable<KeyValuePair<TKey, object?>> after) where TKey : notnull
    {
        var previous = before.ToDictionary(pair => pair.Key, pair => pair.Value);
        var current = after.ToDictionary(pair => pair.Key, pair => pair.Value);
        var changes = new List<Change>();
        foreach (var key in previous.Keys)
            if (!current.ContainsKey(key)) changes.Add(new(ChangeKind.Remove, key));
        foreach (var (key, value) in current)
            if (!previous.TryGetValue(key, out var old) || !SameValue(old, value))
                changes.Add(new(ChangeKind.Set, key, value));

        var commonBefore = previous.Keys.Where(current.ContainsKey);
        var commonAfter = current.Keys.Where(previous.ContainsKey);
        if (!commonBefore.SequenceEqual(commonAfter))
            foreach (var key in current.Keys) changes.Add(new(ChangeKind.Reorder, key));
        return changes.ToArray();
    }

    private static Change[] ItemChanges(object?[] before, IList after)
    {
        var changes = new List<Change>();
        for (var index = 0; index < after.Count; index++)
        {
            var value = after[index];
            if (index >= before.Length || !SameValue(before[index], value))
                changes.Add(new(ChangeKind.Set, index, value));
        }
        for (var index = after.Count; index < before.Length; index++)
            changes.Add(new(ChangeKind.Remove, index));
        return changes.ToArray();
    }

    public sealed class Replay(IReadOnlyList<object> collections, Func<bool> matches,
        Action<ComputedFieldAttempt?> apply, Action rollback)
    {
        public IReadOnlyList<object> Collections { get; } = collections;

        public bool TryApply(ComputedFieldAttempt? attempt = null)
        {
            if (!matches()) return false;
            apply(attempt);
            return true;
        }

        public void Rollback() => rollback();
    }

    // Повторяем запись только в исходном состоянии. После отката поздних записей
    // сохранённое состояние также позволяет отменить этот шаг пробной очереди.
    public Replay CaptureReplay()
    {
        var reads = _snapshots.ToArray();
        var writes = reads.Where(snapshot => snapshot.Changed())
            .Select(snapshot => (Before: snapshot, Apply: snapshot.Capture())).ToArray();
        return new Replay(writes.Select(write => write.Before.Collection).ToArray(),
            () => reads.All(snapshot => !snapshot.Changed()),
            attempt =>
            {
                foreach (var (snapshot, _) in writes) attempt?.Read(snapshot.Collection);
                foreach (var (_, apply) in writes) apply();
            },
            () =>
            {
                foreach (var (snapshot, _) in writes) snapshot.Restore();
            });
    }

    // Сохраняет содержимое затронутых коллекций с исходными ссылками на элементы.
    public sealed class CollectionState
    {
        private readonly Snapshot[] _snapshots;

        private CollectionState(Snapshot[] snapshots) => _snapshots = snapshots;

        public IEnumerable<object> Collections => _snapshots.Select(snapshot => snapshot.Collection);

        public static CollectionState Capture(IEnumerable<object> collections)
        {
            var attempt = new ComputedFieldAttempt();
            foreach (var collection in collections) attempt.Read(collection, includeChildren: false);
            return new(attempt._snapshots.ToArray());
        }

        public CollectionState KeepDifferences() => new(_snapshots.Where(snapshot => snapshot.Changed()).ToArray());

        public void Restore()
        {
            foreach (var snapshot in _snapshots) snapshot.Restore();
        }
    }

    public bool HasChanges => _snapshots.Any(snapshot => snapshot.Changed());

    public IEnumerable<object> ChangedCollections =>
        _snapshots.Where(snapshot => snapshot.Changed()).Select(snapshot => snapshot.Collection);

    public Func<bool> CaptureReadChanges()
    {
        var reads = _snapshots.ToArray();
        return () => reads.Any(snapshot => snapshot.Changed());
    }

    public void PublishWrites(ComputedObjectOrigins origins)
    {
        foreach (var snapshot in _snapshots)
            if (snapshot.Changed()) origins.Publish(snapshot.Collection);
    }

    public bool Contains(object? value) => value is not null && _seen.Contains(value);

    public object? Read(object? value) => Read(value, includeChildren: true);

    private object? Read(object? value, bool includeChildren)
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
                        }, () => PropertyChanges(previous, properties)));

                void Restore(KeyValuePair<string, object?>[] values)
                {
                    properties.Clear();
                    foreach (var (key, item) in values) properties.Add(key, item);
                }
                if (includeChildren)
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
                        }, () => PropertyChanges(Pairs(previous), Pairs(Entries(dictionary)))));

                void Restore(DictionaryEntry[] values)
                {
                    if (!dictionary.IsFixedSize) dictionary.Clear();
                    foreach (var entry in values) dictionary[entry.Key] = entry.Value;
                }
                if (includeChildren)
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
                        }, () => ItemChanges(previous, list)));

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
                if (includeChildren)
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

    private static readonly IEqualityComparer<Change> ChangeComparer = EqualityComparer<Change>.Create(
        (a, b) => a.Kind == b.Kind && Equals(a.Key, b.Key) && SameValue(a.Value, b.Value));

    private static IEnumerable<KeyValuePair<object, object?>> Pairs(IEnumerable<DictionaryEntry> entries) =>
        entries.Select(entry => KeyValuePair.Create(entry.Key, entry.Value));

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
