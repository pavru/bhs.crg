using System.Text.Json;
using BHS.CRG.Application.Generation;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Infrastructure.Generation;

namespace BHS.CRG.Tests.Generation;

/// <summary>Расчётные поля (issue #368): порядок зависимостей, циклы и ошибки в Jint.</summary>
public class ComputedFieldResolverTests
{
    private static SchemaFieldInfo Computed(string key, string expr, string type = "number")
        => new(key, type, null, Computed: true, Expression: expr);

    private static double D(object? v) => Convert.ToDouble(v);

    [Fact]
    public void ResolveRoot_EvaluatesInDependencyOrder()
    {
        var ctx = new GenerationContext();
        ctx.Set("x", JsonSerializer.SerializeToElement(10));
        ctx.Set("y", JsonSerializer.SerializeToElement(5));

        // withTax зависит от computed «sum» → sum обязан вычислиться первым (иначе get("sum") == null).
        var fields = new List<SchemaFieldInfo>
        {
            Computed("withTax", "get(\"sum\") * 1.2"),
            Computed("sum", "get(\"x\") + get(\"y\")"),
        };
        var diags = new List<ResolutionDiagnostic>();

        ComputedFieldResolver.ResolveRoot(ctx, fields, new JintExpressionEvaluator(), diags);

        Assert.Empty(diags);
        Assert.Equal(15.0, D(ctx.Data["sum"]));
        Assert.Equal(18.0, D(ctx.Data["withTax"]));
    }

    [Theory]
    [InlineData("get('b')", "get('a')")]
    [InlineData("get /* комментарий */ ('B')", "get('A')")]
    [InlineData("globalThis.get('B')", "get('A')")]
    [InlineData("this.get('B')", "get('A')")]
    [InlineData("const read = get; read('b')", "get('a') ?? 5")]
    public void ResolveRoot_Cycle_EmitsErrorAndLeavesIndependentFormulaWorking(string forA, string forB)
    {
        var ctx = new GenerationContext();
        var fields = new List<SchemaFieldInfo>
        {
            Computed("a", forA),
            Computed("b", forB),
            Computed("c", "6 * 7"),
        };
        var diags = new List<ResolutionDiagnostic>();

        ComputedFieldResolver.ResolveRoot(ctx, fields, new JintExpressionEvaluator(), diags);

        Assert.Equal(2, diags.Count);
        Assert.All(diags, d => Assert.Equal("computed-cycle", d.Code));
        Assert.All(diags, d => Assert.Equal(DiagnosticSeverity.Error, d.Severity));
        Assert.False(ctx.Data.ContainsKey("a")); // циклические не вычисляются
        Assert.False(ctx.Data.ContainsKey("b"));
        Assert.Equal(42.0, D(ctx.Data["c"]));
    }

    [Fact]
    public void ResolveRoot_UnusedOrderHintDoesNotMoveMutationAfterReaders()
    {
        var ctx = new GenerationContext();
        ctx.Set("active", false);
        var diagnostics = new List<ResolutionDiagnostic>();
        ComputedFieldResolver.ResolveRoot(ctx, [
            Computed("data", "({value: 0})", "complex"),
            Computed("edit", "if (get('active')) get ('later'); get('data').value = 1"),
            Computed("read", "get('data').value"),
            Computed("later", "get('data').value + 10")
        ], new JintExpressionEvaluator(), diagnostics);

        Assert.Empty(diagnostics);
        Assert.Equal(1.0, D(ctx.Data["read"]));
        Assert.Equal(11.0, D(ctx.Data["later"]));
    }

    [Fact]
    public void ResolveRoot_ActualCycleBlocksItsReadersButNotUntakenBranch()
    {
        var ctx = new GenerationContext();
        var diagnostics = new List<ResolutionDiagnostic>();
        ComputedFieldResolver.ResolveRoot(ctx, [
            Computed("reader", "get('a') ?? 7"),
            Computed("a", "const read = get; read('b')"),
            Computed("b", "get('a') ?? 5"),
            Computed("independent", "false ? get('a') : 42")
        ], new JintExpressionEvaluator(), diagnostics);

        Assert.Equal(["reader", "a", "b"], diagnostics.Select(d => d.Path));
        Assert.All(diagnostics, d => Assert.Equal("computed-cycle", d.Code));
        Assert.False(ctx.Data.ContainsKey("reader"));
        Assert.Equal(42.0, D(ctx.Data["independent"]));
    }

    [Fact]
    public void ResolveRoot_CycleDoesNotCommitChangesToAComputedObject()
    {
        var ctx = new GenerationContext();
        var diagnostics = new List<ResolutionDiagnostic>();
        ComputedFieldResolver.ResolveRoot(ctx, [
            Computed("data", "({value: 0})", "complex"),
            Computed("a", "get('data').value++; get('a')")
        ], new JintExpressionEvaluator(), diagnostics);

        Assert.Equal("computed-cycle", Assert.Single(diagnostics).Code);
        Assert.Equal(0, JsonSerializer.SerializeToElement(ctx.Data["data"]).GetProperty("value").GetInt32());
    }

    [Theory]
    [InlineData("boom")]
    [InlineData("get(")]
    [InlineData("get('C') + /(/")]
    public void ResolveRoot_EvalError_EmitsWarningAndKeepsOtherFormulasWorking(string expression)
    {
        var ctx = new GenerationContext();
        var fields = new List<SchemaFieldInfo>
        {
            Computed("next", "get('c') === null ? 7 : 0"),
            Computed("c", expression),
            Computed("independent", "6 * 7"),
        };
        var diags = new List<ResolutionDiagnostic>();

        ComputedFieldResolver.ResolveRoot(ctx, fields, new JintExpressionEvaluator(), diags);

        var d = Assert.Single(diags);
        Assert.Equal("computed-error", d.Code);
        Assert.Equal(DiagnosticSeverity.Warning, d.Severity);
        Assert.Equal("c", d.Path);
        Assert.True(ctx.Data.ContainsKey("c"));
        Assert.Null(ctx.Data["c"]);
        Assert.Equal(7.0, D(ctx.Data["next"]));
        Assert.Equal(42.0, D(ctx.Data["independent"]));
    }

    [Theory]
    [InlineData("get(\"a\") + get('b') + get(\"a\")", "a,b,a")]
    [InlineData("1 + 2", "")]
    [InlineData("get /* get('комментарий') */ ('ключ') + `get('строка') ${get('выражение')}`", "ключ,выражение")]
    [InlineData("({get: () => 1}).get('метод') + 'get(\"строка\")' // get('комментарий')", "")]
    [InlineData("switch (get('условие')) { case 1: let get = () => 1; get('ветка'); }", "условие")]
    [InlineData("((value = get('Код')) => { const get = () => 1; return value; })()", "Код")]
    public void Jint_ReadsOnlyExecutedCallsToTheSuppliedGetter(string expr, string expectedCsv)
    {
        var keys = new List<string>();
        new JintExpressionEvaluator().Evaluate(expr, key =>
        {
            keys.Add(key);
            return 1;
        });
        Assert.Equal(expectedCsv, string.Join(",", keys));
    }

    [Theory]
    [InlineData("1 /* get('код') */")]
    [InlineData("'get(\"код\")'.length > 0 ? 1 : 0")]
    [InlineData("1 // get('код')")]
    [InlineData("((get) => get('код'))(() => 1)")]
    [InlineData("((get, value = get('код')) => value)(() => 1)")]
    [InlineData("(() => { const { get } = { get: () => 1 }; return get('код'); })()")]
    [InlineData("(() => { return get('код'); function get() { return 1; } })()")]
    [InlineData("(() => { if (true) { var get = () => 1; } return get('код'); })()")]
    [InlineData("(() => { try { throw () => 1; } catch (get) { return get('код'); } })()")]
    [InlineData("((globalThis) => globalThis.get('код'))({ get: () => 1 })")]
    [InlineData("function get() { return 1; } globalThis.get('код')")]
    [InlineData("({ get: () => 1, value() { return this.get('код'); } }).value()")]
    [InlineData("(class { static get() { return 1; } static answer = this.get('код'); }).answer")]
    [InlineData("var get = () => 1; get('код')")]
    [InlineData("var get = () => 1; globalThis.get('код')")]
    [InlineData("var get = () => 1; this.get('код')")]
    [InlineData("{ var get = () => 1; get('код'); }")]
    [InlineData("{ var get = () => 1; } get('код')")]
    [InlineData("if (true) { var get = () => 1; get('код'); }")]
    [InlineData("if (true) { var get = () => 1; } get('код')")]
    [InlineData("var get = () => 1, result = get('код'); result")]
    [InlineData("var get = () => 1; { let get; get = null; } get('код')")]
    [InlineData("var globalThis = { get: () => 1 }; globalThis.get('код')")]
    [InlineData("globalThis.get = () => 1; globalThis.get('код')")]
    [InlineData("this.get = () => 1; get('код')")]
    [InlineData("(get = () => 1, get('код'))")]
    [InlineData("switch (1) { case 1: var get = () => 1; get('код'); }")]
    [InlineData("for (var get = () => 1, i = 0; i < 1; i++) { get('код'); }")]
    [InlineData("const read = () => get('код'); var get = () => 1; read()")]
    [InlineData("var get = () => 1; { let globalThis = {}; globalThis.get = () => -1; } get('код')")]
    [InlineData("false ? get('код') : 1")]
    [InlineData("1 || get('код')")]
    [InlineData("false ? get('Код') : 1")]
    public void ResolveRoot_OnlyActualFieldReadsCanCauseACycle(string expression)
    {
        var ctx = new GenerationContext();
        var diagnostics = new List<ResolutionDiagnostic>();

        ComputedFieldResolver.ResolveRoot(ctx, [Computed("Код", expression)], new JintExpressionEvaluator(), diagnostics);

        Assert.Empty(diagnostics);
        Assert.Equal(1.0, D(ctx.Data["Код"]));
    }

    [Theory]
    [InlineData("globalThis.get('код') + 1")]
    [InlineData("((get) => globalThis['get']('код') + get())(() => 1)")]
    [InlineData("this.get('Код') + 1")]
    [InlineData("(() => this['get']('код') + 1)()")]
    [InlineData("((get) => this.get('Код') + get())(() => 1)")]
    [InlineData("get('код') + (/а/.test('а') ? 1 : 0)")]
    [InlineData("{ var get; get('код') + 1; }")]
    [InlineData("var result = get('код'); var get = () => -1; result + 1")]
    [InlineData("var result = get('код'), get = () => -1; result + 1")]
    [InlineData("if (false) { var get = () => -1; } get('код') + 1")]
    [InlineData("var saved = get; var get = () => -1; var get = saved; get('код') + 1")]
    [InlineData("var saved = get; var get = () => -1; get = saved; get('код') + 1")]
    [InlineData("var saved = get; var get = () => -1; if (true) { get = saved; } get('код') + 1")]
    [InlineData("var saved = get; var get = () => -1; for (let i = 0; i < 1; i++) { get = saved; } get('код') + 1")]
    [InlineData("var globalThis = { get }; globalThis.get('код') + 1")]
    [InlineData("var globalThis = { get: () => -1 }; this.get('код') + 1")]
    [InlineData("var saved = get; var globalThis = { get: () => -1 }; globalThis.get = saved; globalThis.get('код') + 1")]
    [InlineData("(function () { return this.get('Код') + 1; })()")]
    [InlineData("(function () { 'use strict'; return this.get('Код') + 1; }).call(globalThis)")]
    [InlineData("var saved = get; var get = () => -1; const total = () => get('Код') + 1; get = saved; total()")]
    [InlineData("var saved = get; var get = () => -1; { let get; globalThis.get = saved; } this.get('Код') + 1")]
    [InlineData("var saved = get; var get = () => -1; var globalThis = { get: saved }; globalThis.get('Код') + 1")]
    [InlineData("const key = 'Код'; get(key) + 1")]
    public void ResolveRoot_GlobalGetStillOrdersFields(string expression)
    {
        var ctx = new GenerationContext();
        var diagnostics = new List<ResolutionDiagnostic>();

        ComputedFieldResolver.ResolveRoot(ctx, [Computed("Итого", expression), Computed("Код", "41")],
            new JintExpressionEvaluator(), diagnostics);

        Assert.Empty(diagnostics);
        Assert.Equal(42.0, D(ctx.Data["Итого"]));
    }

    [Theory]
    [InlineData("0", "f")]
    [InlineData("0 /* get('F0') */", "f")]
    [InlineData("0 /* get('f0') */", "f")]
    [InlineData("'get(\"F0\")'; 0", "f")]
    [InlineData("false ? get('f0') : 0", "f")]
    [InlineData("if (false) { get('F0'); } 0", "f")]
    [InlineData("1 || get('f0'); 0", "f")]
    [InlineData("0 && get('f0')", "f")]
    [InlineData("0 ?? get('f0')", "f")]
    [InlineData("var get = () => 1; get('F0'); 0", "f")]
    [InlineData("0 /* get('F0') */", "F")]
    [InlineData("new Map([['f0', 0]])['get']('f0')", "f")]
    [InlineData("const get = () => 0; get ('f0')", "f")]
    [InlineData("0 === 1 ? get ('f0') : 0", "f")]
    public void ResolveRoot_LongLiteralChainOrdersRealReadsAheadOfFalseHints(string lastFormula, string lookupPrefix)
    {
        var ctx = new GenerationContext();
        var diagnostics = new List<ResolutionDiagnostic>();
        var fields = Enumerable.Range(0, 100)
            .Select(i => Computed($"f{i}", $"get('{lookupPrefix}{i + 1}') + 1")).Append(Computed("f100", lastFormula)).ToList();

        ComputedFieldResolver.ResolveRoot(ctx, fields, new JintExpressionEvaluator(), diagnostics);

        Assert.Empty(diagnostics);
        Assert.Equal(100.0, D(ctx.Data["f0"]));
    }

    [Theory]
    [InlineData(false, "const read = get; read('f1') + 1")]
    [InlineData(true, "const read = get; read('f1') + get('C')")]
    public void ResolveRoot_NewlyReadyFieldsKeepPreviousEvaluationOrder(bool callerFirst, string callerFormula)
    {
        var ctx = new GenerationContext();
        var diagnostics = new List<ResolutionDiagnostic>();
        var fields = Enumerable.Range(1, 33).Reverse()
            .Select(i => Computed($"f{i}", i == 33 ? "get('c')" : $"const read = get; read('f{i + 1}') + get('c')"))
            .Prepend(Computed("C", "1")).ToList();
        fields.Insert(callerFirst ? 0 : fields.Count, Computed("f0", callerFormula));

        ComputedFieldResolver.ResolveRoot(ctx, fields, new JintExpressionEvaluator(), diagnostics);

        Assert.Empty(diagnostics);
        Assert.Equal(34.0, D(ctx.Data["f0"]));
    }

    [Theory]
    [InlineData("new Map([['f0', 0]])['get']('f0')", false)]
    [InlineData("const get = () => 0; get ('f0')", false)]
    [InlineData("get('c') ?? 0", true)]
    public void ResolveRoot_DeferredReadRecoversFromEarlyLaunch(string lastFormula, bool usesCoefficient)
    {
        var ctx = new GenerationContext();
        var diagnostics = new List<ResolutionDiagnostic>();
        var fields = Enumerable.Range(1, 33).Reverse().Select(i => Computed($"f{i}", i == 33 ? lastFormula
            : usesCoefficient ? $"const read = get; read('f{i + 1}') + (get('c') ?? 0) + 1" : $"get('F{i + 1}') + 1"))
            .Append(Computed("f0", "const read = get; read('f1') + 1")).ToList();
        if (usesCoefficient) fields.Add(Computed("C", "0"));

        ComputedFieldResolver.ResolveRoot(ctx, fields, new JintExpressionEvaluator(), diagnostics);

        Assert.Empty(diagnostics);
        Assert.Equal(33.0, D(ctx.Data["f0"]));
    }

    [Theory]
    [InlineData("({ value: 0 })", "const obj = get('data'); obj.value++; read('f1'); obj.value", "0", 1, false)]
    [InlineData("({ counter: {value: 0} })", "read('setup'); const obj = get('data').counter; obj.value++; read('f1'); obj.value",
        "get('data').counter.value += 10", 11, false)]
    [InlineData("({ value: 0 })", "const obj = get('data'); obj.value++; read('f1'); obj.value", "0", 1, true)]
    [InlineData("({ counter: {value: 0} })", "read('setup'); const obj = get('data').counter; obj.value++; read('f1'); obj.value",
        "get('data').counter.value += 10", 11, true)]
    public void DeferredReadRollsBackMutationsAndTentativeResults(
        string dataFormula, string caller, string setupFormula, int expected, bool nested)
    {
        var diagnostics = new List<ResolutionDiagnostic>();
        var evaluator = new CountingEvaluator();
        var fields = Enumerable.Range(1, 32).Select(i => Computed($"f{i}", $"get('data'); get('f' + {i + 1}) + 1"))
            .Prepend(Computed("f0", $"const read = get; {caller}"))
            .Prepend(Computed("data", dataFormula, "complex"))
            .Append(Computed("f33", "get('data'); 0"))
            .Append(Computed("setup", setupFormula)).ToList();

        JsonElement row;
        if (nested)
        {
            row = ResolveRow(fields, evaluator, diagnostics);
        }
        else
        {
            var ctx = new GenerationContext();
            ComputedFieldResolver.ResolveRoot(ctx, fields, evaluator, diagnostics);
            row = JsonSerializer.SerializeToElement(ctx.Data);
        }

        Assert.Empty(diagnostics);
        Assert.True(evaluator.Count > fields.Count);
        Assert.Equal(expected, row.GetProperty("f0").GetInt32());
        var stored = row.GetProperty("data");
        if (stored.TryGetProperty("counter", out var counter)) stored = counter;
        Assert.Equal(expected, stored.GetProperty("value").GetInt32());
    }

    [Theory]
    [InlineData("get('data').value++; get('data').value", 1, false)]
    [InlineData("get('data').value = 0 / 0; 7", 7, true)]
    public void ResolveTree_SerializesFinalNestedComputedValue(string expression, int expected, bool invalid)
    {
        var diagnostics = new List<ResolutionDiagnostic>();
        var row = ResolveRow([Computed("data", "({value: 0})", "complex"), Computed("a", expression)],
            new JintExpressionEvaluator(), diagnostics);

        Assert.Equal(expected, row.GetProperty("a").GetInt32());
        if (invalid)
        {
            Assert.Equal(JsonValueKind.Null, row.GetProperty("data").ValueKind);
            var diagnostic = Assert.Single(diagnostics);
            Assert.Equal("computed-error", diagnostic.Code);
            Assert.Equal("rows[0].data", diagnostic.Path);
        }
        else
        {
            Assert.Empty(diagnostics);
            Assert.Equal(expected, row.GetProperty("data").GetProperty("value").GetInt32());
        }
    }

    private static JsonElement ResolveRow(
        IReadOnlyList<SchemaFieldInfo> fields, IExpressionEvaluator evaluator, List<ResolutionDiagnostic> diagnostics)
    {
        var value = DocumentType.Create("Данные", "ComputedValue", DocumentTypeKind.Composite, null,
            JsonDocument.Parse("""{"fields":[{"key":"value","type":"number"}]}"""), TypeOwner.Core, TypeVisibility.Shared);
        var row = DocumentType.Create("Строка", "ComputedRow", DocumentTypeKind.Composite, null,
            JsonSerializer.SerializeToDocument(new
            {
                fields = fields.Select(f => new {
                    key = f.Key, type = f.Type, typeId = f.Type == "complex" ? (Guid?)value.Id : null,
                    computed = f.Computed, expression = f.Expression
                })
            }), TypeOwner.Core, TypeVisibility.Shared);
        var document = DocumentType.Create("Документ", "ComputedDocument", DocumentTypeKind.Document, null,
            JsonDocument.Parse($$"""{"fields":[{"key":"rows","type":"array","typeId":"{{row.Id}}"}]}"""),
            TypeOwner.Core, TypeVisibility.Shared);
        var ctx = new GenerationContext();
        ctx.Set("rows", JsonSerializer.SerializeToElement(new[] { new { } }));
        ComputedFieldResolver.ResolveTree(ctx, document.Id, new[] { value, row, document }.ToDictionary(type => type.Id),
            evaluator, diagnostics);
        return Assert.IsType<JsonElement>(ctx.Data["rows"])[0];
    }

    [Theory]
    [InlineData("0", null)]
    [InlineData("unknownVariable", "computed-error")]
    [InlineData("get('f' + 17)", "computed-cycle")]
    public void ResolveRoot_DeepDynamicChainKeepsIndependentFormulaWorking(string lastFormula, string? code)
    {
        var ctx = new GenerationContext();
        var diagnostics = new List<ResolutionDiagnostic>();
        var fields = Enumerable.Range(0, 80)
            .Select(i => Computed($"f{i}", $"try {{ get('f' + {i + 1}) + 1; }} catch {{ -999; }}"))
            .Append(Computed("f80", lastFormula)).Append(Computed("independent", "42")).ToList();

        ComputedFieldResolver.ResolveRoot(ctx, fields, new JintExpressionEvaluator(), diagnostics);

        Assert.Equal(code switch { "computed-cycle" => 81, null => 0, _ => 1 }, diagnostics.Count);
        Assert.All(diagnostics, d => Assert.Equal(code, d.Code));
        if (code == "computed-cycle")
            Assert.False(ctx.Data.ContainsKey("f0"));
        else
            Assert.Equal(80.0, D(ctx.Data["f0"]));
        Assert.Equal(42.0, D(ctx.Data["independent"]));
    }

    [Fact]
    public void ResolveRoot_RepeatedDynamicReadsEvaluateTheDependencyOnce()
    {
        var ctx = new GenerationContext();
        var diagnostics = new List<ResolutionDiagnostic>();
        var evaluator = new CountingEvaluator();
        ComputedFieldResolver.ResolveRoot(ctx, [
            Computed("first", "const read = get; read('Код') + read('код')"),
            Computed("second", "const read = get; read('Код') + 1"),
            Computed("Код", "41")
        ], evaluator, diagnostics);

        Assert.Empty(diagnostics);
        Assert.Equal(82.0, D(ctx.Data["first"]));
        Assert.Equal(42.0, D(ctx.Data["second"]));
        Assert.Equal(3, evaluator.Count);
    }

    private sealed class CountingEvaluator : IExpressionEvaluator
    {
        private readonly JintExpressionEvaluator _inner = new();
        public int Count { get; private set; }

        public IEnumerable<string> GetOrderHints(string expression) => _inner.GetOrderHints(expression);

        public object? Evaluate(string expression, Func<string, object?> readField)
        {
            Count++;
            return _inner.Evaluate(expression, readField);
        }
    }

    [Fact]
    public void ResolveRoot_GetPreservesCasePairAndUnambiguousLegacySpelling()
    {
        string[] keys = ["Код", "код", "Пара", "Марка", "Прежнее", "Неоднозначное"];
        var ctx = new GenerationContext(keys);
        ctx.Set("Марка", "А17");
        var diagnostics = new List<ResolutionDiagnostic>();

        ComputedFieldResolver.ResolveRoot(ctx, [
            new("Марка", "string", null),
            Computed("Пара", "get('Код') + ' / ' + get('код')"),
            Computed("Код", "'Север'"), Computed("код", "'Юг'"),
            Computed("Прежнее", "get('марка')"), Computed("Неоднозначное", "get('КОД')")
        ], new JintExpressionEvaluator(), diagnostics);

        Assert.Empty(diagnostics);
        Assert.Equal("Север", ctx.Data["Код"]);
        Assert.Equal("Юг", ctx.Data["код"]);
        Assert.Equal("Север / Юг", ctx.Data["Пара"]);
        Assert.Equal("А17", ctx.Data["Прежнее"]);
        Assert.Null(ctx.Data["Неоднозначное"]);
        var copy = ctx.With("params", new object());
        Assert.Equal("Север", copy.Data["Код"]);
        Assert.Equal("Юг", copy.Data["код"]);
        Assert.False(copy.Data.ContainsKey("КОД"));
    }

    // ── Реальный Jint-вычислитель ────────────────────────────────────────────

    [Fact]
    public void Jint_Evaluates_Arithmetic_And_Get()
    {
        var eval = new JintExpressionEvaluator();
        var vars = new Dictionary<string, object?> { ["a"] = 2.0, ["b"] = 3.0 };
        Assert.Equal(5.0, Convert.ToDouble(eval.Evaluate("get('a') + get('b')", key => vars.GetValueOrDefault(key))));
        Assert.Equal("2шт", eval.Evaluate("get('a') + 'шт'", key => vars.GetValueOrDefault(key)));
        Assert.Null(eval.Evaluate("get('missing')", key => vars.GetValueOrDefault(key)));
    }

    [Fact]
    public void ResolveObject_PrefersComputedFieldOverOldSpellingAndPreservesDeclaredCasePair()
    {
        using var schema = JsonDocument.Parse("""
            {"fields":[
              {"key":"Итого","type":"number","computed":true,"expression":"get('цена') * get('Количество')"},
              {"key":"Цена","type":"number","computed":true,"expression":"get('Расценка') * 2"},
              {"key":"Расценка","type":"number"},{"key":"Количество","type":"number"},
              {"key":"Код","type":"string"},{"key":"код","type":"string"},
              {"key":"Пара","type":"string","computed":true,"expression":"get('Код') + ' / ' + get('код')"}
            ]}
            """);
        var type = DocumentType.Create("Строка расчёта", "LegacyComputedRow", DocumentTypeKind.Composite,
            null, schema, TypeOwner.Core, TypeVisibility.Shared);
        using var data = JsonDocument.Parse("""
            {"цена":1000,"расценка":5,"Количество":3,"Код":"Север","код":"Юг"}
            """);
        var diagnostics = new List<ResolutionDiagnostic>();

        var result = ComputedFieldResolver.ResolveObject(data.RootElement, type.Id, new Dictionary<Guid, DocumentType> { [type.Id] = type },
            new JintExpressionEvaluator(), diagnostics, "Строка");

        Assert.Empty(diagnostics);
        Assert.Equal(30, result.GetProperty("Итого").GetInt32());
        Assert.Equal(10, result.GetProperty("Цена").GetInt32());
        Assert.Equal(1000, result.GetProperty("цена").GetInt32());
        Assert.Equal("Север / Юг", result.GetProperty("Пара").GetString());
    }

    [Theory]
    [InlineData("100 / get('Объём')")]
    [InlineData("0 / get('Объём')")]
    [InlineData("[100 / get('Объём')]")]
    public void ResolveRoot_InvalidJsonResultIsAnIsolatedFieldWarning(string expression)
    {
        var ctx = new GenerationContext();
        ctx.Set("Объём", 0);
        var fields = new List<SchemaFieldInfo>
        {
            Computed("Наименование", "get('Ставка') === null ? 'Завод' : 'Другое'", "string"),
            Computed("Ставка", expression),
            Computed("Независимое", "6 * 7"),
        };
        var diagnostics = new List<ResolutionDiagnostic>();

        ComputedFieldResolver.ResolveRoot(ctx, fields, new JintExpressionEvaluator(), diagnostics);

        var warning = Assert.Single(diagnostics);
        Assert.Equal(DiagnosticSeverity.Warning, warning.Severity);
        Assert.Equal("computed-error", warning.Code);
        Assert.Equal("Ставка", warning.Path);
        Assert.Null(ctx.Data["Ставка"]);
        Assert.Equal("Завод", ctx.Data["Наименование"]);
        Assert.Equal(42.0, D(ctx.Data["Независимое"]));
    }
}
