using System.Runtime.CompilerServices;

namespace BHS.CRG.Application.Generation;

public static partial class ComputedFieldResolver
{
    private static HashSet<string> InputNames(FieldRun run)
    {
        var names = new HashSet<string>();
        var remaining = new Stack<FieldRun>();
        remaining.Push(run);
        while (remaining.TryPop(out var consumer))
            foreach (var (name, input) in consumer.Inputs)
                if (names.Add(name)) remaining.Push(input);
        return names;
    }

    private static bool EquivalentOutput(FieldRun input, FieldRun actual, bool preserveReference)
    {
        if (input.Error?.GetType() != actual.Error?.GetType() || input.Error?.Message != actual.Error?.Message)
            return false;
        if (input.OriginalValue is { } original)
        {
            var sameReference = ReferenceEquals(input.Value, actual.Value);
            if (preserveReference && sameReference) return true;
            if (!sameReference && (input.Reads.Contains(input.Value) || actual.Reads.Contains(actual.Value))) return false;
            return original.Matches(actual.Value);
        }
        return ComputedFieldAttempt.SameValue(input.Value, actual.Value);
    }

    private static bool InputReadsChanged(FieldRun run)
    {
        var seen = new HashSet<FieldRun>(ReferenceEqualityComparer.Instance);
        var remaining = new Stack<FieldRun>();
        remaining.Push(run);
        while (remaining.TryPop(out var input))
        {
            if (!seen.Add(input)) continue;
            if (input.Reads.HasChanges) return true;
            foreach (var next in input.Inputs.Values) remaining.Push(next);
        }
        return false;
    }

    // Проверка кандидата выполняется на живых объектах. Ни результат, ни запись
    // не выходят из пробы. Зависимость с собственной записью ждёт своей очереди.
    private static bool? Probe(string root, string blocked,
        Func<PendingField, FieldEvaluation> evaluate, Func<PendingField, FieldRun, bool> inspect)
    {
        var pending = new HashSet<string> { root, blocked };
        var chain = new Stack<PendingField>();
        chain.Push(new PendingField(root, isolated: true));

        try
        {
            while (true)
            {
                var field = chain.Peek();
                var (run, dependency) = evaluate(field);

                if (dependency is not null)
                {
                    if (!pending.Add(dependency)) return null;
                    var changed = field.Attempt.HasChanges;
                    field.WroteBeforeRead |= changed;
                    chain.Push(new PendingField(dependency, field.Isolated || changed));
                    continue;
                }

                if (field.Key == root) return inspect(field, run);
                if (field.WroteBeforeRead || field.Attempt.HasChanges) return null;

                chain.Pop();
                pending.Remove(field.Key);
                var caller = chain.Peek();
                caller.Inputs.Add(field.Key, run);
                caller.Attempt.Rollback();
                caller.Attempt = new ComputedFieldAttempt();
            }
        }
        finally
        {
            foreach (var field in chain) field.Attempt.Rollback();
        }
    }

    private static string? FindInterveningWriter(string root, IEnumerable<string> candidates,
        HashSet<string> inputs, Func<PendingField, FieldEvaluation> evaluate, Func<bool> inputsStillEquivalent)
    {
        var trial = new ComputedFieldAttempt();
        try
        {
            foreach (var key in candidates)
            {
                ComputedFieldAttempt.Replay? writes = null;
                Probe(key, root, evaluate, (candidate, actual) =>
                {
                    if (candidate.Attempt.HasChanges && !InputNames(actual).Overlaps(inputs))
                        writes = candidate.Attempt.CaptureReplay();
                    return true;
                });
                // Сверяем входы после применения всех уже просмотренных независимых записей.
                if (writes?.TryApply(trial) == true && !inputsStillEquivalent()) return key;
            }
            return null;
        }
        finally
        {
            trial.Rollback();
        }
    }

    // Группа в порядке очереди может использовать общий скаляр, пока каждая запись
    // сохраняет его значение. Журнал откатывает всю пробу при выходе из группы.
    private static List<(string Key, FieldRun Run)>? TryRunStableWriters(IEnumerable<string> candidates,
        string key, FieldRun input, Func<PendingField, ComputedFieldAttempt, FieldEvaluation> evaluate,
        Func<bool> inputStillEquivalent)
    {
        var journal = new ComputedFieldAttempt();
        var runs = new List<(string Key, FieldRun Run)>();
        var accepted = false;
        try
        {
            foreach (var next in candidates)
            {
                var field = new PendingField(next, isolated: true);
                field.Inputs.Add(key, input);
                var (run, dependency) = evaluate(field, journal);
                if (dependency is not null || run.Error is not null
                    || (field.Attempt.HasChanges && !inputStillEquivalent())) return null;
                runs.Add((next, run));
            }
            accepted = true;
            return runs;
        }
        finally
        {
            if (!accepted) journal.Rollback();
        }
    }

    // При исчерпании очереди выполняем зависимость в точке get. Журнал общий
    // для всей ветви, поэтому повторное чтение использует уже записанный результат.
    private static bool TryResolveContextual(string root,
        Func<string, Func<string, FieldRun>, ComputedFieldAttempt, FieldRun> evaluate, Action<string, FieldRun> publish)
    {
        var journal = new ComputedFieldAttempt();
        var active = new HashSet<string>();
        var results = new Dictionary<string, FieldRun>();
        var blocked = false;
        var complete = false;
        try
        {
            Resolve(root);
            complete = true;
        }
        catch (DeferredReadException)
        {
            return false;
        }
        finally
        {
            if (!complete) journal.Rollback();
        }

        foreach (var (key, run) in results) publish(key, run);
        return true;

        FieldRun Resolve(string key)
        {
            if (blocked) throw new DeferredReadException();
            if (results.TryGetValue(key, out var result)) return result;
            if (!active.Add(key) || !RuntimeHelpers.TryEnsureSufficientExecutionStack())
            {
                blocked = true;
                throw new DeferredReadException();
            }

            var run = evaluate(key, Resolve, journal);
            if (blocked) throw new DeferredReadException();
            active.Remove(key);
            results.Add(key, run);
            return run;
        }
    }
}
