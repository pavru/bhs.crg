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
    [InlineData("get(\"a\") + get('b') + get(\"a\")", "a,b")]
    [InlineData("1 + 2", "")]
    [InlineData("get /* get('комментарий') */ ('ключ') + `get('строка') ${get('выражение')}`", "ключ,выражение")]
    [InlineData("obj.get('метод') + 'get(\"строка\")' // get('комментарий')", "")]
    [InlineData("switch (get('условие')) { case 1: let get; get('ветка'); }", "условие")]
    [InlineData("((value = get('Код')) => { const get = () => 1; return value; })()", "Код")]
    public void ReferencedKeys_ExtractsDistinctGetTargets(string expr, string expectedCsv)
    {
        var keys = new JintExpressionEvaluator().ReferencedKeys(expr);
        Assert.Equal(expectedCsv, string.Join(",", keys));
    }

    [Theory]
    [InlineData("1 /* get('код') */", "1")]
    [InlineData("'get(\"код\")'", "get(\"код\")")]
    [InlineData("'текст' // get('код')", "текст")]
    public void ResolveRoot_GetInCommentOrStringIsNotACycle(string expression, string expected)
    {
        var ctx = new GenerationContext();
        var diagnostics = new List<ResolutionDiagnostic>();

        ComputedFieldResolver.ResolveRoot(ctx, [Computed("Код", expression)], new JintExpressionEvaluator(), diagnostics);

        Assert.Empty(diagnostics);
        Assert.Equal(expected, ctx.Data["Код"]?.ToString());
    }

    [Theory]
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
    public void ResolveRoot_LocalGetDoesNotCreateFieldDependency(string expression)
    {
        var ctx = new GenerationContext();
        var diagnostics = new List<ResolutionDiagnostic>();

        ComputedFieldResolver.ResolveRoot(ctx, [Computed("Код", expression)], new JintExpressionEvaluator(), diagnostics);

        Assert.Empty(diagnostics);
        Assert.Equal(1.0, D(ctx.Data["Код"]));
    }

    [Theory]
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
    public void ResolveRoot_GlobalVarInitializerReplacesGetterForFollowingCalls(string expression)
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
    public void ResolveRoot_GlobalGetStillOrdersFields(string expression)
    {
        var ctx = new GenerationContext();
        var diagnostics = new List<ResolutionDiagnostic>();

        ComputedFieldResolver.ResolveRoot(ctx, [Computed("Итого", expression), Computed("Код", "41")],
            new JintExpressionEvaluator(), diagnostics);

        Assert.Empty(diagnostics);
        Assert.Equal(42.0, D(ctx.Data["Итого"]));
    }

    [Fact]
    public void ResolveRoot_ComputedCasePairRemainsDistinctForDependentFormula()
    {
        string[] keys = ["Код", "код", "Пара"];
        var ctx = new GenerationContext(keys);
        var diagnostics = new List<ResolutionDiagnostic>();

        ComputedFieldResolver.ResolveRoot(ctx, [
            Computed("Пара", "get('Код') + ' / ' + get('код')"),
            Computed("Код", "'Север'"), Computed("код", "'Юг'")
        ], new JintExpressionEvaluator(), diagnostics);

        Assert.Empty(diagnostics);
        Assert.Equal("Север", ctx.Data["Код"]);
        Assert.Equal("Юг", ctx.Data["код"]);
        Assert.Equal("Север / Юг", ctx.Data["Пара"]);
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
        Assert.Equal(5.0, Convert.ToDouble(eval.Evaluate("get('a') + get('b')", vars)));
        Assert.Equal("2шт", eval.Evaluate("get('a') + 'шт'", vars)); // JS: 2 + строка = конкатенация
        Assert.Null(eval.Evaluate("get('missing')", vars));          // нет переменной → null
    }

    [Fact]
    public void Jint_GetUsesExactKeysAndUnambiguousLegacySpelling()
    {
        var eval = new JintExpressionEvaluator();
        var vars = new Dictionary<string, object?> { ["Код"] = "Север", ["код"] = "Юг", ["Марка"] = "А17" };
        Assert.Equal("Север", eval.Evaluate("get('Код')", vars));
        Assert.Equal("Юг", eval.Evaluate("get('код')", vars));
        Assert.Equal("А17", eval.Evaluate("get('марка')", vars));
        Assert.Null(eval.Evaluate("get('КОД')", vars));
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
