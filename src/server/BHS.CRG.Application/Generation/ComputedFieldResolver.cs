using System.Collections;
using System.Text.Json;
using System.Text.RegularExpressions;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Documents;

namespace BHS.CRG.Application.Generation;

/// <summary>
/// Резолвер расчётных полей (issue #368). Фаза 1 — верхний уровень (<see cref="ResolveRoot"/>); фаза 2
/// (#370) — рекурсивный обход дерева контекста (<see cref="ResolveTree"/>) по образцу
/// <see cref="TypeStamper"/>: расчётные поля вычисляются в КАЖДОМ объекте (inline complex, элементы
/// array/doc-array, вложенные) в его собственном скоупе (siblings объекта). Тип объекта = сырой
/// <c>_typeId</c> (факт. тип ссылки) ⟶ объявленный тип поля. Штатный get вычисляет зависимости
/// внутри текущего объекта. Цикл → Error, ошибка формулы → null+Warning.
/// Значения живут в контексте, в реквизиты не пишутся; <c>_typeId</c> сохраняется для TypeStamper.
/// </summary>
public static partial class ComputedFieldResolver
{
    private static readonly JsonElement NullValue = JsonSerializer.SerializeToElement<object?>(null);
    private static readonly Regex LegacyOrderHint = new(@"get\(\s*[""']([^""']+)[""']\s*\)", RegexOptions.Compiled);

    private const string CycleCode = "computed-cycle";

    private sealed class DeferredReadException : Exception { }

    private sealed record FieldRun(
        object? Value, JsonElement Json, Exception? Error, Dictionary<string, FieldRun> Inputs, ComputedFieldAttempt Reads)
    {
        public ComputedFieldAttempt? Snapshot { get; private set; }
        public ComputedFieldAttempt.Replay? Replay { get; set; }

        public void TrackOutput()
        {
            if (!HasSharedObject(Value)) return;
            Snapshot = new ComputedFieldAttempt();
            Snapshot.Read(Value);
        }
    }

    private readonly record struct FieldEvaluation(FieldRun Run, string? Dependency, bool ReplayMismatch);

    private sealed class PendingField(string key, bool isolated)
    {
        public string Key { get; } = key;
        public bool Isolated { get; } = isolated;
        public Dictionary<string, FieldRun> Inputs { get; } = [];
        public bool WroteBeforeRead { get; set; }
        public ComputedFieldAttempt Attempt { get; set; } = new();
    }

    /// <summary>
    /// Фаза 2 (#370): вычисляет расчётные поля по всему дереву — верхний уровень + вложенные составные.
    /// </summary>
    public static void ResolveTree(
        GenerationContext ctx, Guid documentTypeId,
        IReadOnlyDictionary<Guid, DocumentType> byId,
        IExpressionEvaluator evaluator, List<ResolutionDiagnostic> diagnostics)
    {
        var fields = DocumentTypeSchemaReader.EffectiveFields(documentTypeId, byId).ToDictionary(f => f.Key);

        // 1) Верхний уровень (ctx.Data).
        ResolveRoot(ctx, fields.Values.ToList(), evaluator, diagnostics);

        // 2) Рекурсия в составные подполя (значения — JsonElement; расчётные корня уже стали CLR и не объекты).
        foreach (var key in ctx.Data.Keys.ToList())
        {
            if (ctx.Data[key] is not JsonElement je) continue;
            var childType = CompositeTypeOf(key, fields);
            ctx.Set(key, ResolveObject(je, childType, byId, evaluator, diagnostics, key));
        }
    }

    /// <summary>Фаза 1: расчётные поля верхнего уровня; результат инжектится в <paramref name="ctx"/>.</summary>
    public static void ResolveRoot(
        GenerationContext ctx, IReadOnlyList<SchemaFieldInfo> effectiveFields,
        IExpressionEvaluator evaluator, List<ResolutionDiagnostic> diagnostics)
    {
        var computed = effectiveFields
            .Where(f => f.Computed && !string.IsNullOrWhiteSpace(f.Expression))
            .ToList();
        if (computed.Count == 0) return;

        var schemaKeys = effectiveFields.Select(f => f.Key).ToLookup(key => key, StringComparer.OrdinalIgnoreCase);
        var scope = BuildVars(ctx.Data, schemaKeys);
        var evaluated = RunComputedInScope(computed, scope, evaluator, diagnostics, path: "");
        foreach (var key in evaluated.Keys)
            ctx.Set(key, scope[key]);
    }

    /// <summary>Вычисляет поля развёрнутого объекта и его вложенных значений.</summary>
    public static JsonElement ResolveObject(
        JsonElement v, Guid? declaredTypeId,
        IReadOnlyDictionary<Guid, DocumentType> byId,
        IExpressionEvaluator evaluator, List<ResolutionDiagnostic> diagnostics, string path)
    {
        if (v.ValueKind == JsonValueKind.Array)
            return JsonSerializer.SerializeToElement(
                v.EnumerateArray().Select((it, i) => ResolveObject(it, declaredTypeId, byId, evaluator, diagnostics, $"{path}[{i}]")).ToList());
        if (v.ValueKind != JsonValueKind.Object) return v;

        Guid? actualFromRef = null;
        foreach (var p in v.EnumerateObject())
        {
            if (p.Name == "$ref") return v; // неразрешённая ссылка — не данные
            if (p.Name == TypeStamper.TypeIdKey && p.Value.ValueKind == JsonValueKind.String
                && Guid.TryParse(p.Value.GetString(), out var tid)) actualFromRef = tid;
        }

        var typeId = actualFromRef ?? declaredTypeId;
        var fields = typeId is { } t
            ? DocumentTypeSchemaReader.EffectiveFields(t, byId).ToDictionary(f => f.Key)
            : null;

        // Пересобираем объект, рекурсируя в подполя (все ключи сохраняем, включая _typeId для TypeStamper).
        var dict = new Dictionary<string, JsonElement>();
        foreach (var p in v.EnumerateObject())
        {
            var childDeclared = fields is not null ? CompositeTypeOf(p.Name, fields) : null;
            dict[p.Name] = ResolveObject(p.Value, childDeclared, byId, evaluator, diagnostics, $"{path}.{p.Name}");
        }

        // Вычисляем computed-поля ЭТОГО типа против siblings объекта.
        if (fields is not null)
        {
            var computed = fields.Values.Where(f => f.Computed && !string.IsNullOrWhiteSpace(f.Expression)).ToList();
            if (computed.Count > 0)
            {
                var schemaKeys = fields.Keys.ToLookup(key => key, StringComparer.OrdinalIgnoreCase);
                var scope = BuildVars(dict, schemaKeys);
                foreach (var (key, result) in RunComputedInScope(computed, scope, evaluator, diagnostics, path))
                    dict[key] = result;
            }
        }
        return JsonSerializer.SerializeToElement(dict);
    }

    // В scope остаются живые значения для зависимых формул. Итоговый JSON отражает изменения всех формул.
    private static Dictionary<string, JsonElement> RunComputedInScope(
        List<SchemaFieldInfo> computed, Dictionary<string, object?> scope,
        IExpressionEvaluator evaluator, List<ResolutionDiagnostic> diagnostics, string path)
    {
        var byKey = computed.ToDictionary(f => f.Key);
        var keys = scope.Keys.ToLookup(key => key, StringComparer.OrdinalIgnoreCase);
        var evaluated = new Dictionary<string, JsonElement>();
        var previews = new Dictionary<string, FieldRun>();

        IEnumerable<string> SyntaxHints(SchemaFieldInfo field) => evaluator.GetOrderHints(field.Expression!);
        var order = EvaluationOrder(byKey, LegacyHints).ToList();
        if (order.Count != byKey.Count)
        {
            var pending = byKey.Keys.Except(order).ToDictionary(key => key, key => byKey[key]);
            // Сохраняем рабочий порядок базового расчёта. Разбор синтаксиса помогает оставшимся полям.
            order.AddRange(EvaluationOrder(pending, field => SyntaxHints(field)
                .Select(hint => ResolveKey(hint, keys)).OfType<string>()));
            order.AddRange(pending.Keys.Except(order));
        }

        var priorities = order.Select((key, index) => (key, index)).ToDictionary(item => item.key, item => item.index);
        var ready = new PriorityQueue<string, int>(priorities.Select(entry => (entry.Key, entry.Value)));
        var waiters = new Dictionary<string, List<string>>();
        var waitingFields = new HashSet<string>();
        var contextualWriters = new HashSet<string>();
        while (true)
        {
            while (ready.TryDequeue(out var key, out _))
            {
                if (evaluated.ContainsKey(key) || waitingFields.Contains(key)) continue;
                if (EvaluateChain(key) is { } dependency) Wait(key, dependency);
            }

            // Обычная очередь сохраняет порядок независимых формул. Если он больше
            // не даёт продвижения, проверяем ветви, доступные только с записью до get.
            var recovered = false;
            foreach (var key in order)
            {
                if (evaluated.ContainsKey(key) || !contextualWriters.Contains(key)) continue;
                EvaluateChain(key, allowNestedWrites: true);
                if (!evaluated.ContainsKey(key)) continue;
                recovered = true;
                break;
            }
            if (!recovered) break;
        }

        // Оставшиеся поля ждут друг друга по цепочкам фактических чтений.
        foreach (var field in computed)
        {
            if (!evaluated.TryGetValue(field.Key, out var json))
            {
                diagnostics.Add(new ResolutionDiagnostic(DiagnosticSeverity.Error, PathOf(path, field.Key),
                    $"Циклическая зависимость расчётного поля «{Title(field)}».", CycleCode));
                continue;
            }
            if (json.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Object or JsonValueKind.Array)) continue;

            try
            {
                evaluated[field.Key] = JsonSerializer.SerializeToElement(scope[field.Key]);
            }
            catch (Exception ex)
            {
                ReportError(field, ex);
                scope[field.Key] = null;
                evaluated[field.Key] = NullValue;
            }
        }
        return evaluated;

        void Wait(string key, string dependency)
        {
            if (!waitingFields.Add(key)) return;
            if (!waiters.TryGetValue(dependency, out var waiting))
                waiters.Add(dependency, waiting = []);
            waiting.Add(key);
        }

        string? EvaluateChain(string root, bool allowNestedWrites = false)
        {
            if (!allowNestedWrites && previews.TryGetValue(root, out var cached)) return PublishWhenReady(root, cached);

            var chain = new Stack<PendingField>();
            var pending = new HashSet<string> { root };
            chain.Push(new PendingField(root, isolated: false));
            string? waitingFor = null;
            try
            {
                while (true)
                {
                    var field = chain.Peek();
                    var (run, dependency, replayMismatch) = EvaluateField(field);
                    if (replayMismatch) return waitingFor;
                    var changed = field.Attempt.HasChanges;
                    var nestedWrites = run.Inputs.Values.Any(input => input.Replay is not null);
                    if (dependency is not null)
                    {
                        if (field.Key == root) waitingFor = dependency;
                        if (!pending.Add(dependency)) return waitingFor;
                        field.WroteBeforeRead |= changed;
                        // До возврата зависимости ей видны записи перед get. Такие чтения
                        // принадлежат этой попытке и не попадают в общий кэш.
                        chain.Push(new PendingField(dependency, field.Isolated || changed));
                        continue;
                    }

                    if (changed || field.WroteBeforeRead || nestedWrites)
                    {
                        if (field.Key == root)
                        {
                            if (!field.WroteBeforeRead && !nestedWrites
                                && InterveningWriter(field, run) is { } writer)
                                return writer;

                            chain.Pop();
                            SaveWrittenObjects(run);
                            CommitNestedWrites(run);
                            Commit(root, run, changed: true);
                            return null;
                        }

                        if (!allowNestedWrites || !field.Isolated)
                        {
                            if (field.Isolated) contextualWriters.Add(root);
                            else WaitForWriter(chain);
                            return waitingFor;
                        }

                        run.Replay = field.Attempt.CaptureReplay();
                        field.Attempt.Rollback();
                    }
                    else
                    {
                        if (field.Key != root || run.Inputs.Count > 0)
                        {
                            run.TrackOutput();
                            if (!field.Isolated) previews[field.Key] = run;
                        }
                        if (field.Key == root)
                        {
                            chain.Pop();
                            return PublishWhenReady(root, run);
                        }
                    }

                    pending.Remove(chain.Pop().Key);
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

        void WaitForWriter(Stack<PendingField> chain)
        {
            // Записывающий хвост ждёт своей очереди. Остальные звенья
            // тоже ждут вместо повторного прохода из каждого корня.
            var next = chain.Peek().Key;
            foreach (var caller in chain.Skip(1))
            {
                Wait(caller.Key, next);
                next = caller.Key;
            }
        }

        void CommitNestedWrites(FieldRun root)
        {
            var remaining = new Stack<FieldRun>();
            remaining.Push(root);
            while (remaining.TryPop(out var run))
            {
                foreach (var (key, input) in run.Inputs)
                {
                    if (input.Replay is null || evaluated.ContainsKey(key)) continue;
                    Commit(key, input, changed: false);
                    remaining.Push(input);
                }
            }
        }

        // Несколько пробных полей могут вернуть один и тот же объект. Сохраняем
        // подтверждённую запись и у источника, иначе повторный расчёт создаст его заново.
        void SaveWrittenObjects(FieldRun writer)
        {
            var visited = new HashSet<string>();
            var remaining = new Stack<FieldRun>();
            remaining.Push(writer);
            while (remaining.TryPop(out var run))
            {
                foreach (var (name, input) in run.Inputs)
                {
                    if (evaluated.ContainsKey(name) || !visited.Add(name)) continue;
                    remaining.Push(input);
                    if (input.Snapshot?.HasChanges != true || InputReadsChanged(input)) continue;
                    scope[name] = input.Value;
                    evaluated.Add(name, default);
                }
            }
        }

        string? PublishWhenReady(string key, FieldRun run)
        {
            // Пока хотя бы одно чтение пробное, итог потребителя может измениться.
            foreach (var input in run.Inputs.Keys)
                if (!evaluated.ContainsKey(input)) return input;
            Commit(key, run, changed: false);
            return null;
        }

        void Commit(string key, FieldRun run, bool changed)
        {
            if (run.Error is { } error) ReportError(byKey[key], error);
            previews.Remove(key);
            evaluated.Add(key, run.Json);
            scope[key] = run.Value;

            if (changed)
            {
                previews.Clear();
                // Условия прежних ожиданий могли измениться вместе с общим объектом.
                foreach (var waiting in waiters.Values)
                    foreach (var waiter in waiting) ready.Enqueue(waiter, priorities[waiter]);
                waiters.Clear();
                waitingFields.Clear();
            }
            else if (waiters.Remove(key, out var woken))
            {
                foreach (var waiter in woken)
                {
                    waitingFields.Remove(waiter);
                    ready.Enqueue(waiter, priorities[waiter]);
                }
            }
        }

        string? InterveningWriter(PendingField field, FieldRun run)
        {
            if (run.Inputs.Count == 0) return null;

            // Запись может опередить чистых читателей, но не другую запись,
            // после которой пробный аргумент изменится до своего расчёта.
            var inputs = new Dictionary<string, FieldRun>();
            var remaining = new Stack<FieldRun>();
            remaining.Push(run);
            while (remaining.TryPop(out var consumer))
                foreach (var (name, input) in consumer.Inputs)
                    if (inputs.TryAdd(name, input)) remaining.Push(input);

            var first = priorities[field.Key] + 1;
            var end = inputs.Keys.Max(name => priorities[name]);
            if (first >= end) return null;

            var replay = field.Attempt.CaptureReplay();
            field.Attempt.Rollback();
            for (var index = first; index < end; index++)
            {
                var key = order[index];
                if (inputs.ContainsKey(key) || evaluated.ContainsKey(key) || waitingFields.Contains(key)) continue;
                if (Probe(key, field.Key, isolated: false, EvaluateField, (candidate, _) =>
                    candidate.Attempt.HasChanges && inputs.Values.Any(input => input.Reads.HasChanges)
                    && run.Inputs.Any(input => !StillEquivalent(input))) == true)
                    return key;
            }

            field.Attempt = new ComputedFieldAttempt();
            if (!replay.TryApply(field.Attempt))
                throw new InvalidOperationException("The formula's input changed during a rolled-back probe.");
            return null;

            bool StillEquivalent(KeyValuePair<string, FieldRun> input) =>
                !InputReadsChanged(input.Value) || Probe(input.Key, field.Key, isolated: true, EvaluateField,
                    (probe, actual) => !probe.Attempt.HasChanges && actual.Error == input.Value.Error
                        && ComputedFieldAttempt.SameValue(actual.Value, input.Value.Value)) == true;
        }

        FieldEvaluation EvaluateField(PendingField current)
        {
            var f = byKey[current.Key];
            var attempt = current.Attempt;
            string? deferredField = null;
            var mismatched = false;
            var inputs = new Dictionary<string, FieldRun>();
            object? value = null;
            Exception? error = null;
            var json = NullValue;
            try
            {
                value = evaluator.Evaluate(f.Expression!, ReadField);
                // Соседняя формула может исправить объект до сериализации. Скалярные
                // результаты и массивы без общих объектов проверяются сразу.
                if (deferredField is null)
                    json = HasSharedObject(value) ? default : JsonSerializer.SerializeToElement(value);
            }
            catch (Exception ex)
            {
                error = ex;
                value = null;
            }

            return new(new FieldRun(value, json, error, inputs, attempt), deferredField, mismatched);

            object? ReadField(string requested)
            {
                if (deferredField is not null || mismatched) throw new DeferredReadException();
                if (ResolveKey(requested, keys) is not { } field) return null;
                if (!byKey.ContainsKey(field) || evaluated.ContainsKey(field)) return attempt.Read(scope[field]);
                if (!inputs.TryGetValue(field, out var input)
                    && !current.Inputs.TryGetValue(field, out input)
                    && !current.Isolated && !attempt.HasChanges)
                    previews.TryGetValue(field, out input);

                if (input is not null)
                {
                    if (inputs.TryAdd(field, input) && input.Replay?.TryApply(attempt) == false)
                    {
                        mismatched = true;
                        throw new DeferredReadException();
                    }
                    return attempt.Read(input.Value);
                }

                deferredField = field;
                throw new DeferredReadException();
            }
        }

        void ReportError(SchemaFieldInfo field, Exception ex) =>
            diagnostics.Add(new ResolutionDiagnostic(DiagnosticSeverity.Warning, PathOf(path, field.Key),
                $"Ошибка расчётного поля «{Title(field)}»: {ex.Message}", "computed-error"));
    }

    private static bool HasSharedObject(object? value)
    {
        if (value is IDictionary or IDictionary<string, object?>) return true;
        if (value is not IList list) return false;

        // Jint передаёт элементы массива в новый JS-массив, сохраняя ссылки на объекты.
        var pending = new Stack<IList>();
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        pending.Push(list);
        while (pending.TryPop(out var items))
        {
            if (!seen.Add(items)) continue;
            foreach (var item in items)
            {
                if (item is IDictionary or IDictionary<string, object?>) return true;
                if (item is IList nested) pending.Push(nested);
            }
        }
        return false;
    }

    private static Dictionary<string, object?> BuildVars<T>(IReadOnlyDictionary<string, T> data,
        ILookup<string, string> schemaKeys)
    {
        var scope = new Dictionary<string, object?>(StringComparer.Ordinal);
        var storedKeys = data.Keys.ToLookup(key => key, StringComparer.OrdinalIgnoreCase);
        foreach (var keys in schemaKeys)
        {
            var oldKey = keys.Count() == 1 ? OnlyKey(storedKeys[keys.Key]) : null;
            foreach (var key in keys)
            {
                if (!data.TryGetValue(key, out var value) && oldKey is not null) value = data[oldKey];
                scope[key] = ToClr(value);
            }
        }
        // Реквизиты вне схемы по-прежнему доступны формулам, если не скрывают объявленное поле.
        foreach (var (key, value) in data)
            if (!schemaKeys.Contains(key)) scope[key] = ToClr(value);
        return scope;
    }

    private static string? ResolveKey(string key, ILookup<string, string> keys)
    {
        var matches = keys[key];
        return matches.Contains(key, StringComparer.Ordinal) ? key : OnlyKey(matches);
    }

    private static string? OnlyKey(IEnumerable<string> keys) => keys.Take(2).ToArray() is [var match] ? match : null;

    /// <summary>Объявленный composite-тип поля (complex/doc-ref/array/doc-array), иначе null.</summary>
    private static Guid? CompositeTypeOf(string key, IReadOnlyDictionary<string, SchemaFieldInfo> fields)
        => fields.TryGetValue(key, out var f) && f.TypeId is { } tid
           && (DocumentTypeSchemaReader.IsSingleComposite(f.Type) || DocumentTypeSchemaReader.IsMultiValued(f.Type))
            ? tid : null;

    // Подсказки задают порядок запуска. Циклы определяются по фактическим чтениям.
    private static IEnumerable<string> EvaluationOrder(
        Dictionary<string, SchemaFieldInfo> computed, Func<SchemaFieldInfo, IEnumerable<string>> getHints)
    {
        var dependencies = new Dictionary<string, int>();
        var dependents = computed.Keys.ToDictionary(key => key, _ => new List<string>());
        foreach (var (key, field) in computed)
        {
            var count = 0;
            foreach (var dependency in getHints(field).Where(computed.ContainsKey).Distinct())
            {
                dependents[dependency].Add(key);
                count++;
            }
            dependencies.Add(key, count);
        }

        var ready = new Queue<string>(computed.Keys.Where(key => dependencies[key] == 0));
        while (ready.TryDequeue(out var key))
        {
            yield return key;
            foreach (var dependent in dependents[key])
                if (--dependencies[dependent] == 0)
                    ready.Enqueue(dependent);
        }
    }

    private static IEnumerable<string> LegacyHints(SchemaFieldInfo field) =>
        LegacyOrderHint.Matches(field.Expression!).Select(match => match.Groups[1].Value);

    // JsonElement → CLR-примитив для движка (число → double; строка/bool как есть; объект/массив → сырой
    // JSON-текст). Не-JSON значения (напр. резолвнутый enum-label — строка) отдаём как есть.
    private static object? ToClr(object? v) => v switch
    {
        JsonElement el => el.ValueKind switch
        {
            JsonValueKind.String => el.GetString(),
            JsonValueKind.Number => el.GetDouble(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => el.GetRawText(),
        },
        _ => v,
    };

    private static string PathOf(string path, string key) => string.IsNullOrEmpty(path) ? key : $"{path}.{key}";
    private static string Title(SchemaFieldInfo f) => f.Title ?? f.Key;
}
