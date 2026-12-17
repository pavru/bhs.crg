namespace BHS.CRG.Application.Generation;

public static partial class ComputedFieldResolver
{
    private sealed class InterveningWriterTrial
    {
        private sealed record Candidate(FieldRun Run, ComputedFieldAttempt.Replay? Writes);
        private sealed record AppliedField(string Key, Candidate Candidate, int Position, int Checkpoint);

        private sealed record Prediction(AppliedField Writer, string Input, FieldRun Initial, FieldRun Expected)
        {
            public TrialWithoutWriter? Alternate { get; set; }
        }

        private sealed class TrialWithoutWriter(int revision, int nextPosition)
        {
            public int Revision { get; } = revision;
            public int NextPosition { get; set; } = nextPosition;
            public ComputedFieldAttempt.CollectionState? State { get; set; }
            public Dictionary<string, FieldRun> Results { get; } = [];
        }

        private readonly string _root;
        private readonly Func<PendingField, FieldEvaluation> _evaluate;
        private readonly Func<ReadTrialField, bool> _inputsStillEquivalent;
        private readonly string[] _order;
        private readonly Dictionary<string, int> _priorities;
        private readonly SortedSet<int> _ready;
        private readonly Dictionary<string, AppliedField> _available = [];
        private readonly List<AppliedField> _applied = [];
        private readonly Dictionary<string, string> _waiting = [];
        private readonly Dictionary<string, List<Prediction>> _predictions = [];
        private readonly Dictionary<(string Writer, string Input), HashSet<string>> _required = [];
        private readonly Stack<Action> _undo = new();
        private readonly Dictionary<string, int> _provisionalReads = [];
        private string? _intervening;
        private int _scheduleRevision;

        public InterveningWriterTrial(string root, IEnumerable<string> candidates, Func<PendingField, FieldEvaluation> evaluate,
            Func<ReadTrialField, bool> inputsStillEquivalent)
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
                        var (candidate, dependency) = EvaluateCandidate(key, ReadAvailable);
                        if (dependency is not null)
                        {
                            _waiting.Add(key, dependency);
                            _undo.Push(() => _waiting.Remove(key));
                            continue;
                        }
                        if (candidate is null || candidate.Writes?.TryApply() == false) continue;

                        var field = new AppliedField(key, candidate, _applied.Count, checkpoint);
                        _available.Add(key, field);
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

        private FieldRun? ReadAvailable(string key) => _available.GetValueOrDefault(key)?.Candidate.Run;

        private (Candidate? Candidate, string? Dependency) EvaluateCandidate(string key, ReadTrialField available,
            string? without = null)
        {
            string? dependency = null;
            Candidate? result = null;
            Probe(key, _root, available, _evaluate, (field, actual) =>
            {
                result = new(actual, field.Attempt.HasChanges ? field.Attempt.CaptureReplay() : null);
                return true;
            }, (reader, name) =>
            {
                // Проверяем условие ожидания только на фактически выполненном get.
                dependency = name == without ? name : _required.GetValueOrDefault((reader, name))
                    ?.FirstOrDefault(before => available(before) is null);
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
                    var actual = ReadInput(name, prediction.Writer.Key, ReadAvailable);
                    if ((actual is null || !EquivalentOutput(prediction.Expected, actual, preserveReference: false))
                        && IsIndependentInvalidation(prediction, field))
                        return prediction;
                }
            }
            return null;
        }

        private bool IsIndependentInvalidation(Prediction prediction, AppliedField invalidator)
        {
            // Без ранней записи проверяем только наблюдаемое изменение входа.
            // Результат поздней формулы и её запись в соседнее свойство могут отличаться.
            var writer = prediction.Writer;
            // Новое ожидание меняет расписание пробы, включая отложенные чтения.
            if (prediction.Alternate is not { } alternate || alternate.Revision != _scheduleRevision)
                prediction.Alternate = alternate = new TrialWithoutWriter(_scheduleRevision, writer.Position);
            var start = alternate.NextPosition;
            var collections = new HashSet<object>(alternate.State?.Collections ?? [], ReferenceEqualityComparer.Instance);
            for (var index = start; index <= invalidator.Position; index++)
                if (_applied[index].Candidate.Writes is { } writes)
                    collections.UnionWith(writes.Collections);

            var currentState = ComputedFieldAttempt.CollectionState.Capture(collections);
            var journal = new ComputedFieldAttempt();
            ComputedFieldAttempt.CollectionState alternateState;
            bool independent;
            try
            {
                for (var index = invalidator.Position; index >= start; index--)
                    _applied[index].Candidate.Writes?.Rollback();
                alternate.State?.Restore();

                // При следующем расхождении продолжаем с сохранённой точки.
                for (var index = Math.Max(start, writer.Position + 1); index < invalidator.Position; index++)
                    Advance(_applied[index].Key);

                var name = prediction.Input;
                var publishesInput = invalidator.Key == name;
                var before = publishesInput ? null : ReadInput(name, writer.Key, ReadAlternate);
                var candidate = Advance(invalidator.Key);
                independent = publishesInput
                    ? candidate is not null && !EquivalentOutput(prediction.Initial, candidate.Run, preserveReference: false)
                    : candidate?.Writes is not null && InputChanged(before, ReadInput(name, writer.Key, ReadAlternate));

                collections.UnionWith(journal.ChangedCollections);
                alternateState = ComputedFieldAttempt.CollectionState.Capture(collections);
            }
            finally
            {
                try { journal.Rollback(); }
                finally { currentState.Restore(); }
            }

            alternate.NextPosition = invalidator.Position + 1;
            alternate.State = alternateState.KeepDifferences();
            return independent;

            Candidate? Advance(string key)
            {
                var (candidate, _) = EvaluateCandidate(key, ReadAlternate, without: writer.Key);
                if (candidate is null || candidate.Writes?.TryApply(journal) == false) return null;
                alternate.Results.Add(key, candidate.Run);
                return candidate;
            }

            FieldRun? ReadAlternate(string key)
            {
                if (alternate.Results.TryGetValue(key, out var result)) return result;
                var field = _available.GetValueOrDefault(key);
                return field is not null && field.Position < writer.Position ? field.Candidate.Run : null;
            }
        }

        private static bool InputChanged(FieldRun? before, FieldRun? after) =>
            before is null ? after is not null : after is null || !EquivalentOutput(before, after, preserveReference: false);

        private void Publish(AppliedField field)
        {
            var key = field.Key;
            if (_predictions.Remove(key, out var consumed))
            {
                foreach (var prediction in consumed) prediction.Alternate = null;
                _undo.Push(() => _predictions.Add(key, consumed));
            }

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
                var expected = InputReadsChanged(input) ? ReadInput(name, key, ReadAvailable) ?? input : input;
                watchers.Add(new(field, name, input, expected));
                _undo.Push(() => watchers.RemoveAt(watchers.Count - 1));
            }

            if (_intervening is null && !_inputsStillEquivalent(ReadAvailable))
            {
                _intervening = key;
                _undo.Push(() => _intervening = null);
            }
        }

        private FieldRun? ReadInput(string name, string writer, ReadTrialField available)
        {
            FieldRun? result = null;
            Probe(name, writer, available, _evaluate, (field, run) =>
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
            if (!prerequisites.Add(prerequisite)) return false;
            _scheduleRevision++;
            return true;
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
