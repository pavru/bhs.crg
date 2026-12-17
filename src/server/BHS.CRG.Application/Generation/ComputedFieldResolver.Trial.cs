namespace BHS.CRG.Application.Generation;

public static partial class ComputedFieldResolver
{
    private sealed class InterveningWriterTrial
    {
        private sealed record Candidate(FieldRun Run, ComputedFieldAttempt.Replay? Writes, ComputedFieldAttempt.Effects? Effects);
        private sealed record AppliedField(string Key, Candidate Candidate, int Position, int Checkpoint);
        private sealed record Prediction(AppliedField Writer, string Input, FieldRun Expected);

        private readonly string _root;
        private readonly Func<PendingField, FieldEvaluation> _evaluate;
        private readonly Func<IReadOnlyDictionary<string, FieldRun>, bool> _inputsStillEquivalent;
        private readonly string[] _order;
        private readonly Dictionary<string, int> _priorities;
        private readonly SortedSet<int> _ready;
        private readonly Dictionary<string, FieldRun> _available = [];
        private readonly List<AppliedField> _applied = [];
        private readonly Dictionary<string, string> _waiting = [];
        private readonly Dictionary<string, List<Prediction>> _predictions = [];
        private readonly Dictionary<(string Writer, string Input), HashSet<string>> _required = [];
        private readonly Stack<Action> _undo = new();
        private readonly Dictionary<string, int> _provisionalReads = [];
        private string? _intervening;

        public InterveningWriterTrial(string root, IEnumerable<string> candidates, Func<PendingField, FieldEvaluation> evaluate,
            Func<IReadOnlyDictionary<string, FieldRun>, bool> inputsStillEquivalent)
        {
            _root = root;
            _evaluate = evaluate;
            _inputsStillEquivalent = inputsStillEquivalent;
            _order = candidates.ToArray();
            _priorities = TrialPriorities(_order);
            _ready = new SortedSet<int>(_priorities.Values);
        }

        public string? Run()
        {
            try
            {
                while (true)
                {
                    while (_ready.Count != 0)
                    {
                        var checkpoint = _undo.Count;
                        var index = _ready.Min;
                        _ready.Remove(index);
                        _undo.Push(() => _ready.Add(index));

                        var key = _order[index];
                        var (candidate, dependency) = EvaluateCandidate(key);
                        if (dependency is not null)
                        {
                            _waiting.Add(key, dependency);
                            _undo.Push(() => _waiting.Remove(key));
                            continue;
                        }
                        if (candidate is null || candidate.Writes?.TryApply() == false) continue;

                        var field = new AppliedField(key, candidate, _applied.Count, checkpoint);
                        _available.Add(key, candidate.Run);
                        _applied.Add(field);
                        _undo.Push(() => RemoveLast(field));

                        if (FindInvalidatedPrediction(field) is { } invalidated)
                        {
                            if (!Require(invalidated, key)) return key;
                            // Сохраняем пройденную часть очереди и переигрываем с писателя,
                            // который впервые воспользовался преждевременным значением.
                            Rewind(Checkpoint(invalidated.Writer));
                            continue;
                        }

                        Publish(field);
                        if (_intervening is not null && _predictions.Count == 0) return _intervening;
                    }

                    var restart = _undo.Count;
                    foreach (var watchers in _predictions.Values)
                    foreach (var prediction in watchers)
                        if (Require(prediction, prediction.Input))
                            restart = Math.Min(restart, Checkpoint(prediction.Writer));
                    if (restart == _undo.Count) return _intervening;
                    Rewind(restart);
                }
            }
            finally
            {
                Rewind(0);
            }
        }

        private (Candidate? Candidate, string? Dependency) EvaluateCandidate(string key, string? without = null)
        {
            string? dependency = null;
            Candidate? result = null;
            Probe(key, _root, _available, _evaluate, (field, actual) =>
            {
                actual.TrackOutput();
                result = field.Attempt.HasChanges
                    ? new(actual, field.Attempt.CaptureReplay(), field.Attempt.CaptureEffects())
                    : new(actual, null, null);
                return true;
            }, (reader, name) =>
            {
                // Проверяем условие ожидания только на фактически выполненном get.
                dependency = name == without ? name : _required.GetValueOrDefault((reader, name))
                    ?.FirstOrDefault(before => !_available.ContainsKey(before));
                if (dependency is null && without is null && _waiting.ContainsKey(name)) dependency = name;
                return dependency is not null;
            });

            if (result?.Writes is null)
                dependency ??= result?.Run.Inputs.Keys.FirstOrDefault(_priorities.ContainsKey);
            return dependency is not null || (result?.Writes is null && result?.Run.Inputs.Count > 0)
                ? (null, dependency)
                : (result, null);
        }

        private Prediction? FindInvalidatedPrediction(AppliedField field)
        {
            if (_predictions.TryGetValue(field.Key, out var published))
                foreach (var prediction in published)
                    if (!EquivalentOutput(prediction.Expected, field.Candidate.Run, preserveReference: false)
                        && IsIndependentInvalidation(prediction, field))
                        return prediction;

            if (field.Candidate.Writes is null) return null;
            // Проверяем и промежуточное состояние. Следующая запись может вернуть
            // входу исходное значение до его публикации.
            foreach (var (name, watchers) in _predictions)
            {
                if (name == field.Key) continue;
                foreach (var prediction in watchers)
                {
                    if (!InputReadsChanged(prediction.Expected)) continue;
                    var actual = ReadInput(name, prediction.Writer.Key);
                    if ((actual is null || !EquivalentOutput(prediction.Expected, actual, preserveReference: false))
                        && IsIndependentInvalidation(prediction, field))
                        return prediction;
                }
            }
            return null;
        }

        private bool IsIndependentInvalidation(Prediction prediction, AppliedField invalidator)
        {
            // Поздняя запись может сама зависеть от преждевременной через общий
            // объект, даже если нет явного get. Воспроизводим только участок между
            // ними, исключив раннего писателя, и проверяем результат и эффект.
            var start = prediction.Writer.Position;
            var suffix = _applied.GetRange(start, _applied.Count - start);
            for (var i = suffix.Count - 1; i >= 0; i--) RemoveLast(suffix[i]);

            try
            {
                foreach (var previous in suffix.Skip(1).SkipLast(1))
                {
                    var (result, _) = EvaluateCandidate(previous.Key, without: prediction.Writer.Key);
                    if (result is not null && result.Writes?.TryApply() != false)
                    {
                        _available.Add(previous.Key, result.Run);
                        _applied.Add(previous with { Candidate = result });
                    }
                }

                var publishesInput = invalidator.Key == prediction.Input;
                var before = publishesInput ? null : ReadInput(prediction.Input, prediction.Writer.Key);
                var (alternate, _) = EvaluateCandidate(invalidator.Key, without: prediction.Writer.Key);
                if (alternate is null || !EquivalentOutput(invalidator.Candidate.Run, alternate.Run, preserveReference: true))
                    return false;
                if (publishesInput && invalidator.Candidate.Writes is null)
                    return !EquivalentOutput(prediction.Expected, alternate.Run, preserveReference: false);

                if (invalidator.Candidate.Effects is not { } effects || alternate.Effects is not { } other
                    || !effects.Matches(other) || alternate.Writes?.TryApply() != true)
                    return false;
                _available.Add(invalidator.Key, alternate.Run);
                _applied.Add(invalidator with { Candidate = alternate });
                if (publishesInput) return true;

                var after = ReadInput(prediction.Input, prediction.Writer.Key);
                return before is null ? after is not null
                    : after is null || !EquivalentOutput(before, after, preserveReference: false);
            }
            finally
            {
                while (_applied.Count > start) RemoveLast(_applied[^1]);
                foreach (var field in suffix)
                {
                    if (field.Candidate.Writes?.TryApply() == false)
                        throw new InvalidOperationException("The trial state changed during a rolled-back probe.");
                    _available.Add(field.Key, field.Candidate.Run);
                    _applied.Add(field);
                }
            }
        }

        private void Publish(AppliedField field)
        {
            var key = field.Key;
            if (_predictions.Remove(key, out var consumed))
                _undo.Push(() => _predictions.Add(key, consumed));

            foreach (var (waiting, dependency) in _waiting.Where(entry =>
                field.Candidate.Writes is not null || entry.Value == key).ToArray())
            {
                _waiting.Remove(waiting);
                var index = _priorities[waiting];
                _ready.Add(index);
                _undo.Push(() =>
                {
                    _ready.Remove(index);
                    _waiting.Add(waiting, dependency);
                });
            }
            if (field.Candidate.Writes is null) return;

            // Прежняя проба могла вычислить писателя без записи в другом
            // состоянии. Новое ожидание затрагивает и такой ранний результат.
            foreach (var name in InputNames(field.Candidate.Run))
                if (_priorities.ContainsKey(name) && _provisionalReads.TryAdd(name, field.Checkpoint))
                    _undo.Push(() => _provisionalReads.Remove(name));

            foreach (var (name, input) in field.Candidate.Run.Inputs)
            {
                if (!_priorities.ContainsKey(name)) continue;
                if (!_predictions.TryGetValue(name, out var watchers))
                {
                    _predictions.Add(name, watchers = []);
                    _undo.Push(() => _predictions.Remove(name));
                }
                var expected = InputReadsChanged(input) ? ReadInput(name, key) ?? input : input;
                watchers.Add(new(field, name, expected));
                _undo.Push(() => watchers.RemoveAt(watchers.Count - 1));
            }

            if (_intervening is null && !_inputsStillEquivalent(_available))
            {
                _intervening = key;
                _undo.Push(() => _intervening = null);
            }
        }

        private FieldRun? ReadInput(string name, string writer)
        {
            FieldRun? result = null;
            Probe(name, writer, _available, _evaluate, (field, run) =>
            {
                if (field.WroteBeforeRead || field.Attempt.HasChanges) return false;
                run.TrackOutput();
                result = run;
                return true;
            }, (_, dependency) => dependency == _root);
            return result;
        }

        private bool Require(Prediction prediction, string prerequisite)
        {
            var pair = (prediction.Writer.Key, prediction.Input);
            if (!_required.TryGetValue(pair, out var prerequisites)) _required.Add(pair, prerequisites = []);
            return prerequisites.Add(prerequisite);
        }

        private int Checkpoint(AppliedField field) =>
            _provisionalReads.GetValueOrDefault(field.Key, field.Checkpoint);

        private void Rewind(int checkpoint)
        {
            while (_undo.Count > checkpoint) _undo.Pop()();
        }

        private void RemoveLast(AppliedField field)
        {
            _applied.RemoveAt(_applied.Count - 1);
            _available.Remove(field.Key);
            field.Candidate.Writes?.Rollback();
        }
    }
}
