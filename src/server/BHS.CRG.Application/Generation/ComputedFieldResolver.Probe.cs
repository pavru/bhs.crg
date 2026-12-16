using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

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
        var original = preserveReference ? input.OriginalObject : input.OriginalValue;
        if (original is null) return ComputedFieldAttempt.SameValue(input.Value, actual.Value);
        return original.Matches(ComputedValueSnapshot.Capture(actual.Value, actual.Reads.Contains, actual.Origins,
            compareSharedContents: !preserveReference));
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
    private static bool? Probe(string root, string? blocked, IReadOnlyDictionary<string, FieldRun>? available,
        Func<PendingField, FieldEvaluation> evaluate, Func<PendingField, FieldRun, bool> inspect)
    {
        var pending = new HashSet<string> { root };
        if (blocked is not null) pending.Add(blocked);
        var chain = new Stack<PendingField>();
        chain.Push(new PendingField(root, isolated: true, available));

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
                    chain.Push(new PendingField(dependency, field.Isolated || changed, available));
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
        Func<PendingField, FieldEvaluation> evaluate, Func<IReadOnlyDictionary<string, FieldRun>, bool> inputsStillEquivalent)
    {
        var trial = new ComputedFieldAttempt();
        var available = new Dictionary<string, FieldRun>();
        try
        {
            foreach (var key in candidates)
            {
                FieldRun? result = null;
                ComputedFieldAttempt.Replay? writes = null;
                Probe(key, root, available, evaluate, (candidate, actual) =>
                {
                    result = actual;
                    if (candidate.Attempt.HasChanges) writes = candidate.Attempt.CaptureReplay();
                    return true;
                });
                if (result is null || writes?.TryApply(trial) == false) continue;

                // Чистое поле с пробными входами в обычной очереди ждёт их публикации.
                if (writes is not null || result.Inputs.Count == 0) available.Add(key, result);
                // Состояние пробы сохраняет записи и готовые результаты просмотренного префикса.
                if (writes is not null && !inputsStillEquivalent(available)) return key;
            }
            return null;
        }
        finally
        {
            trial.Rollback();
        }
    }

    private static bool WriterInputsEquivalent(string root, FieldRun run, ComputedFieldAttempt.Effects effects,
        IReadOnlyDictionary<string, FieldRun> available, Func<PendingField, FieldEvaluation> evaluate)
    {
        var verifyWriter = false;
        foreach (var (key, input) in run.Inputs)
        {
            if (!InputReadsChanged(input)) continue;
            if (Probe(key, root, available, evaluate, (probe, actual) =>
            {
                if (probe.Attempt.HasChanges) return false;
                if (EquivalentOutput(input, actual, preserveReference: false)) return true;
                if (input.OriginalValue is null || !EquivalentOutput(input, actual, preserveReference: true)) return false;

                // Та же общая ссылка может измениться в свойстве, которое формула не читает.
                verifyWriter = true;
                return true;
            }) != true) return false;
        }

        return !verifyWriter || Probe(root, blocked: null, available, evaluate, (probe, actual) =>
            EquivalentOutput(run, actual, preserveReference: true) && effects.Matches(probe.Attempt.CaptureEffects())) == true;
    }

    // Группа в порядке очереди может использовать общий скаляр, пока каждая запись
    // сохраняет его значение. Журнал откатывает всю пробу при выходе из группы.
    private static List<(string Key, FieldRun Run)>? TryRunStableWriters(IEnumerable<string> candidates,
        string key, FieldRun input, Func<PendingField, ComputedFieldAttempt, FieldEvaluation> evaluate,
        Func<bool> inputStillEquivalent)
    {
        var journal = new ComputedFieldAttempt();
        var runs = new List<(string Key, FieldRun Run)>();
        var available = new Dictionary<string, FieldRun>();
        var priorities = candidates.Select((name, index) => (name, index))
            .ToDictionary(candidate => candidate.name, candidate => candidate.index);
        var ready = new PriorityQueue<string, int>(priorities.Select(entry => (entry.Key, entry.Value)));
        var waiting = new Dictionary<string, string>();
        var deferred = new HashSet<string>();
        var accepted = false;
        try
        {
            while (ready.TryDequeue(out var next, out _))
            {
                var field = new PendingField(next, isolated: true, available);
                field.Inputs.Add(key, input);
                var (run, dependency) = evaluate(field, journal);
                var changed = field.Attempt.HasChanges;
                if (dependency is not null)
                {
                    if (changed || next == dependency || !priorities.ContainsKey(dependency)) return null;
                    waiting.Add(next, dependency);
                    deferred.Add(next);
                    continue;
                }

                // Поле, начавшее писать после отложенного get, проверяет обычная очередь.
                if (run.Error is not null || (changed && (deferred.Contains(next) || !inputStillEquivalent())))
                    return null;
                runs.Add((next, run));
                available.Add(next, run);

                // Запись может переключить фактическую ветку даже у ожидающего читателя.
                foreach (var candidate in waiting.Where(entry => changed || entry.Value == next).Select(entry => entry.Key).ToArray())
                {
                    waiting.Remove(candidate);
                    ready.Enqueue(candidate, priorities[candidate]);
                }
            }
            if (waiting.Count != 0) return null;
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
            if (!active.Add(key))
            {
                blocked = true;
                throw new DeferredReadException();
            }

            // Внешний Jint ждёт возврата get, включая его локальные ссылки. На границе
            // стека продолжаем ветвь последовательно на свежем стеке с тем же журналом.
            return RuntimeHelpers.TryEnsureSufficientExecutionStack()
                ? EvaluateDependency()
                : ContinueOnFreshStack(EvaluateDependency);

            FieldRun EvaluateDependency()
            {
                var run = evaluate(key, Resolve, journal);
                if (blocked) throw new DeferredReadException();
                active.Remove(key);
                results.Add(key, run);
                return run;
            }
        }
    }

    private static FieldRun ContinueOnFreshStack(Func<FieldRun> continuation)
    {
        FieldRun? result = null;
        ExceptionDispatchInfo? failure = null;
        var worker = new Thread(() =>
        {
            try
            {
                result = continuation();
            }
            catch (Exception exception)
            {
                failure = ExceptionDispatchInfo.Capture(exception);
            }
        }) { IsBackground = true };
        worker.Start();
        worker.Join();
        failure?.Throw();
        return result!;
    }
}
