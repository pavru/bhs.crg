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
            if (input.ReadsChanged) return true;
            foreach (var next in input.Inputs.Values) remaining.Push(next);
        }
        return false;
    }

    // Проверка кандидата выполняется на живых объектах. Ни результат, ни запись
    // не выходят из пробы. Зависимость с собственной записью ждёт своей очереди.
    private static bool? Probe(string root, string? blocked, IReadOnlyDictionary<string, FieldRun>? available,
        Func<PendingField, FieldEvaluation> evaluate, Func<PendingField, FieldRun, bool> inspect,
        Func<string, string, bool>? isWaiting = null, Action<string>? waitingForWriter = null)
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
                    if (!pending.Add(dependency) || isWaiting?.Invoke(field.Key, dependency) == true) return null;
                    var changed = field.Attempt.HasChanges;
                    field.WroteBeforeRead |= changed;
                    chain.Push(new PendingField(dependency, field.Isolated || changed, available));
                    continue;
                }

                if (field.Key == root) return inspect(field, run);
                if (field.WroteBeforeRead || field.Attempt.HasChanges)
                {
                    if (waitingForWriter is not null && !chain.Skip(1).Any(frame => frame.WroteBeforeRead))
                        waitingForWriter(field.Key);
                    return null;
                }

                run.TrackOutput();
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
        var priorities = TrialPriorities(candidates);
        var required = new Dictionary<(string Writer, string Input), HashSet<string>>();
        while (true)
        {
            var (retry, intervening) = RunTrial();
            if (!retry) return intervening;
        }

        (bool Retry, string? Intervening) RunTrial()
        {
            var trial = new ComputedFieldAttempt();
            var available = new Dictionary<string, FieldRun>();
            var ready = TrialQueue(priorities);
            var waiting = new Dictionary<string, string>();
            var predictions = new Dictionary<string, List<(string Writer, FieldRun Expected)>>();
            string? intervening = null;
            try
            {
                while (ready.TryDequeue(out var key, out _))
                {
                    string? dependency = null;
                    FieldRun? result = null;
                    ComputedFieldAttempt.Replay? writes = null;
                    Probe(key, root, available, evaluate, (candidate, actual) =>
                    {
                        result = actual;
                        if (candidate.Attempt.HasChanges) writes = candidate.Attempt.CaptureReplay();
                        return true;
                    }, (reader, name) =>
                    {
                        // Проверяем условие ожидания только на фактически выполненном get.
                        var prerequisite = required.GetValueOrDefault((reader, name))
                            ?.FirstOrDefault(before => !available.ContainsKey(before));
                        dependency = prerequisite ?? (waiting.ContainsKey(name) ? name : null);
                        return dependency is not null;
                    });

                    if (writes is null)
                        dependency ??= result?.Inputs.Keys.FirstOrDefault(priorities.ContainsKey);
                    if (dependency is not null)
                    {
                        waiting.Add(key, dependency);
                        continue;
                    }
                    if (result is null || writes?.TryApply(trial) == false) continue;
                    if (writes is null && result.Inputs.Count != 0) continue;

                    if (predictions.Remove(key, out var predicted))
                    {
                        foreach (var (writer, expected) in predicted)
                        {
                            if (EquivalentOutput(expected, result, preserveReference: false)) continue;
                            return RequireInput(writer, key, key) ? (true, null) : (false, key);
                        }
                    }

                    available.Add(key, result);
                    WakeTrial(key, writes is not null, waiting, priorities, ready);
                    if (writes is not null)
                    {
                        // Проверяем промежуточное состояние, даже если следующая запись
                        // вернёт входу исходное значение до его публикации.
                        foreach (var (name, watchers) in predictions)
                        foreach (var (writer, expected) in watchers)
                        {
                            if (!InputReadsChanged(expected)) continue;
                            if (Probe(name, writer, available, evaluate, (field, actual) =>
                                !field.WroteBeforeRead && !field.Attempt.HasChanges
                                    && EquivalentOutput(expected, actual, preserveReference: false)) == true)
                                continue;
                            return RequireInput(writer, name, key) ? (true, null) : (false, key);
                        }

                        foreach (var (name, input) in result.Inputs)
                        {
                            if (!priorities.ContainsKey(name)) continue;
                            if (!predictions.TryGetValue(name, out var watchers))
                                predictions.Add(name, watchers = []);
                            watchers.Add((key, AfterOwnWrites(name, key, input, available)));
                        }
                        if (intervening is null && !inputsStillEquivalent(available)) intervening = key;
                    }
                    if (intervening is not null && predictions.Count == 0) return (false, intervening);
                }

                if (predictions.Count == 0) return (false, intervening);
                var retry = false;
                foreach (var (name, watchers) in predictions)
                    foreach (var (writer, _) in watchers) retry |= RequireInput(writer, name, name);
                return (retry, retry ? null : intervening);
            }
            finally
            {
                trial.Rollback();
            }
        }

        FieldRun AfterOwnWrites(string name, string writer, FieldRun input,
            IReadOnlyDictionary<string, FieldRun> available)
        {
            if (!InputReadsChanged(input)) return input;
            var expected = input;
            Probe(name, writer, available, evaluate, (field, result) =>
            {
                if (field.WroteBeforeRead || field.Attempt.HasChanges) return false;
                result.TrackOutput();
                expected = result;
                return true;
            });
            return expected;
        }

        bool RequireInput(string writer, string input, string prerequisite)
        {
            var key = (writer, input);
            if (!required.TryGetValue(key, out var prerequisites)) required.Add(key, prerequisites = []);
            return prerequisites.Add(prerequisite);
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
        string writer, string key, FieldRun input, Func<PendingField, FieldEvaluation> probeField,
        Func<PendingField, ComputedFieldAttempt, FieldEvaluation> evaluate,
        Func<bool> inputStillEquivalent)
    {
        var journal = new ComputedFieldAttempt();
        var runs = new List<(string Key, FieldRun Run)>();
        var available = new Dictionary<string, FieldRun> { [key] = input };
        var priorities = TrialPriorities(candidates);
        var ready = TrialQueue(priorities);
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
                    if (changed || next == dependency) return null;
                    if (!priorities.ContainsKey(dependency))
                    {
                        dependency = WaitOutside(next, dependency);
                        if (dependency is null) return null;
                    }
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
                WakeTrial(next, changed, waiting, priorities, ready);
            }
            if (waiting.Values.Any(priorities.ContainsKey)) return null;
            accepted = true;
            return runs;
        }
        finally
        {
            if (!accepted) journal.Rollback();
        }

        string? WaitOutside(string reader, string dependency)
        {
            string? pendingWriter = null;
            var pure = Probe(reader, writer, available, probeField,
                (candidate, actual) => !candidate.WroteBeforeRead
                    && !candidate.Attempt.HasChanges && actual.Error is null,
                waitingForWriter: name => pendingWriter = name);

            // Если внешнее поле само ждёт запись внутри группы, возобновляем
            // читателя после неё. Внешняя запись остаётся в обычной очереди.
            return pure == true ? dependency : pendingWriter;
        }
    }

    private static Dictionary<string, int> TrialPriorities(IEnumerable<string> names) =>
        names.Select((name, index) => (name, index)).ToDictionary(candidate => candidate.name, candidate => candidate.index);

    private static PriorityQueue<string, int> TrialQueue(Dictionary<string, int> priorities) =>
        new(priorities.Select(entry => (entry.Key, entry.Value)));

    private static void WakeTrial(string key, bool changed, Dictionary<string, string> waiting,
        Dictionary<string, int> priorities, PriorityQueue<string, int> ready)
    {
        foreach (var candidate in waiting.Where(entry => changed || entry.Value == key).Select(entry => entry.Key).ToArray())
        {
            waiting.Remove(candidate);
            ready.Enqueue(candidate, priorities[candidate]);
        }
    }

    // При исчерпании очереди выполняем зависимость в точке get. Журнал общий
    // для всей ветви, поэтому повторное чтение использует уже записанный результат.
    private static bool TryResolveContextual(string root,
        Func<string, Func<string, FieldRun>, ComputedFieldAttempt, FieldRun> evaluate, Action<string, FieldRun> publish,
        Action<ComputedFieldAttempt> publishWrites)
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

        publishWrites(journal);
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
