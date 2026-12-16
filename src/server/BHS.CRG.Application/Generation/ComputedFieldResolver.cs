using System.Collections;
using System.Runtime.CompilerServices;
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
public static class ComputedFieldResolver
{
    private static readonly JsonElement NullValue = JsonSerializer.SerializeToElement<object?>(null);
    private static readonly Regex LegacyOrderHint = new(@"get\(\s*[""']([^""']+)[""']\s*\)", RegexOptions.Compiled);

    // Вложенное чтение оставляет вызывающий JS-движок активным. Длинные цепочки
    // с литеральными ключами заранее упорядочиваются и обходятся без вложенности.
    private const int MaxPendingFields = 32;
    private const string CycleCode = "computed-cycle";

    private sealed class DeferredReadException : Exception { }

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
        var active = new HashSet<string>();
        var blocked = new HashSet<string>();
        var suspended = new HashSet<string>();
        var retries = new Stack<string>();
        var attempt = new ComputedFieldAttempt();
        string? deferredField = null;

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

        foreach (var root in order)
        {
            var key = root;
            while (true)
            {
                deferredField = null;
                var diagnosticCount = diagnostics.Count;
                EvaluateField(key);
                var rollback = deferredField is not null || blocked.Contains(key);
                attempt.Finish(rollback);
                if (rollback) diagnostics.RemoveRange(diagnosticCount, diagnostics.Count - diagnosticCount);
                if (deferredField is { } next)
                {
                    // Движки уже вышли со стека. Сначала вычисляем запрошенное поле,
                    // затем повторяем только незавершённую формулу.
                    suspended.Add(key);
                    retries.Push(key);
                    key = next;
                    continue;
                }

                if (!retries.TryPop(out var retry)) break;
                suspended.Remove(retry);
                key = retry;
            }
        }

        foreach (var field in computed)
        {
            if (blocked.Contains(field.Key))
                diagnostics.Add(new ResolutionDiagnostic(DiagnosticSeverity.Error, PathOf(path, field.Key),
                    $"Циклическая зависимость расчётного поля «{Title(field)}».", CycleCode));
            if (!evaluated.TryGetValue(field.Key, out var json)
                || json.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Object or JsonValueKind.Array)) continue;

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

        void EvaluateField(string key)
        {
            if (evaluated.ContainsKey(key) || blocked.Contains(key)) return;
            if (active.Contains(key) || suspended.Contains(key))
            {
                blocked.Add(key);
                return;
            }
            if (active.Count > 0 && (active.Count >= MaxPendingFields || !RuntimeHelpers.TryEnsureSufficientExecutionStack()))
            {
                deferredField = key;
                return;
            }

            var f = byKey[key];
            active.Add(key);
            try
            {
                var value = evaluator.Evaluate(f.Expression!, requested => ReadField(key, requested));
                if (deferredField is not null || blocked.Contains(key)) return;
                // Соседняя формула может исправить объект до сериализации. Скалярные
                // результаты и массивы без общих объектов проверяются сразу.
                Save(key, value, HasSharedObject(value) ? default : JsonSerializer.SerializeToElement(value));
            }
            catch (Exception ex)
            {
                if (deferredField is not null || blocked.Contains(key)) return;
                ReportError(f, ex);
                Save(key, null, NullValue);
            }
            finally
            {
                active.Remove(key);
            }
        }

        object? ReadField(string caller, string requested)
        {
            if (deferredField is not null) throw new DeferredReadException();
            if (blocked.Contains(caller) || ResolveKey(requested, keys) is not { } key) return null;
            if (byKey.ContainsKey(key)) EvaluateField(key);
            if (deferredField is not null) throw new DeferredReadException();
            if (!blocked.Contains(key)) return attempt.Read(scope[key]);
            blocked.Add(caller);
            return null;
        }

        void Save(string key, object? value, JsonElement json)
        {
            var previous = scope[key];
            attempt.OnRollback(() =>
            {
                scope[key] = previous;
                evaluated.Remove(key);
            });
            evaluated[key] = json;
            scope[key] = value;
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
