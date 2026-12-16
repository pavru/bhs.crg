using System.Collections;

namespace BHS.CRG.Application.Generation;

// Jint может изменить объект, полученный по ссылке. В пределах одной попытки сохраняем
// содержимое коллекций при первом чтении и откатываем незавершённое вычисление целиком.
internal sealed class ComputedFieldAttempt
{
    private readonly HashSet<object> _seen = new(ReferenceEqualityComparer.Instance);
    private readonly Stack<Action> _undo = new();

    public void OnRollback(Action undo) => _undo.Push(undo);

    public object? Read(object? value)
    {
        switch (value)
        {
            case IDictionary<string, object?> properties when _seen.Add(properties):
            {
                var previous = properties.ToArray();
                if (!properties.IsReadOnly) OnRollback(() =>
                {
                    properties.Clear();
                    foreach (var (key, item) in previous) properties.Add(key, item);
                });
                foreach (var (_, item) in previous) Read(item);
                break;
            }
            case IDictionary dictionary when _seen.Add(dictionary):
            {
                var previous = new List<DictionaryEntry>();
                foreach (DictionaryEntry entry in dictionary) previous.Add(entry);
                if (!dictionary.IsReadOnly) OnRollback(() =>
                {
                    if (!dictionary.IsFixedSize) dictionary.Clear();
                    foreach (var entry in previous) dictionary[entry.Key] = entry.Value;
                });
                foreach (var entry in previous) Read(entry.Value);
                break;
            }
            case IList list when _seen.Add(list):
            {
                var previous = list.Cast<object?>().ToArray();
                if (!list.IsReadOnly) OnRollback(() =>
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
                });
                foreach (var item in previous) Read(item);
                break;
            }
        }
        return value;
    }

    public void Finish(bool rollback)
    {
        if (rollback)
            while (_undo.TryPop(out var undo)) undo();
        _undo.Clear();
        _seen.Clear();
    }
}
