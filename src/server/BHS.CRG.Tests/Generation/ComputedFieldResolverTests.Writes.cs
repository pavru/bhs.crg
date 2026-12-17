using BHS.CRG.Application.Generation;
using BHS.CRG.Infrastructure.Generation;
using Xunit.Abstractions;

namespace BHS.CRG.Tests.Generation;

public partial class ComputedFieldResolverTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Issue2358_TwoWritersUseTheBranchSeenByTheDependency(bool nested, bool separateObjects)
    {
        var diagnostics = new List<ResolutionDiagnostic>();
        var update = separateObjects ? "get('other').updated += 1" : "get('data').updated = 1";
        var fields = new[]
        {
            Computed("data", "({value: 0, updated: 0})", "complex"),
            Computed("other", "({updated: 0})", "complex"),
            Computed("a", "(get('data').value = 1, get ('b') ?? 1)"),
            Computed("b", $"get('data').value === 0 ? (get ('a') ?? 2) : ({update})")
        };
        var row = ResolveFields(fields, new JintExpressionEvaluator(), diagnostics, nested);

        Assert.Empty(diagnostics);
        Assert.Equal(1, row.GetProperty("a").GetInt32());
        Assert.Equal(1, row.GetProperty("b").GetInt32());
        Assert.Equal(1, row.GetProperty("data").GetProperty("value").GetInt32());
        Assert.Equal(1, row.GetProperty(separateObjects ? "other" : "data").GetProperty("updated").GetInt32());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Issue2358_ConditionalAliasIsRecomputedAfterTheWrite(bool nested)
    {
        var diagnostics = new List<ResolutionDiagnostic>();
        var row = ResolveFields([
            Computed("data", "({value: 0})", "complex"),
            Computed("writer", "(get ('alias')?.value ?? 0) + (get('data').value = 1)"),
            Computed("reader", "get('data').value"),
            Computed("alias", "get('data').value === 0 ? get('data') : ({value: 10})", "complex")
        ], new JintExpressionEvaluator(), diagnostics, nested);

        Assert.Empty(diagnostics);
        Assert.Equal(1, row.GetProperty("writer").GetInt32());
        Assert.Equal(1, row.GetProperty("reader").GetInt32());
        Assert.Equal(1, row.GetProperty("data").GetProperty("value").GetInt32());
        Assert.Equal(10, row.GetProperty("alias").GetProperty("value").GetInt32());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Issue2358_ConditionalObjectRechecksTransitiveInputs(bool nested)
    {
        var diagnostics = new List<ResolutionDiagnostic>();
        var row = ResolveFields([
            Computed("data", "({value: 0})", "complex"),
            Computed("writer", "(get ('alias').value = 1, get('data').value = 1)"),
            Computed("alias", "({value: get ('selector')})", "complex"),
            Computed("selector", "get('data').value === 0 ? 0 : 10")
        ], new JintExpressionEvaluator(), diagnostics, nested);

        Assert.Empty(diagnostics);
        Assert.Equal(10, row.GetProperty("alias").GetProperty("value").GetInt32());
    }

    [Theory]
    [InlineData(false, "get('data').value = 1")]
    [InlineData(true, "get('data').value = 1")]
    [InlineData(false, "get('data').value = get ('offset')")]
    [InlineData(true, "get('data').value = get ('offset')")]
    public void Issue2358_WriterUsesAmountAfterTheInterveningEdit(bool nested, string edit)
    {
        var diagnostics = new List<ResolutionDiagnostic>();
        var row = ResolveFields([
            Computed("data", "({value: 0, paid: 0})", "complex"),
            Computed("writer", "get('data').paid = (get ('amount') ?? 2)"),
            Computed("edit", edit),
            Computed("amount", "get('data').value + 1"),
            Computed("reader", "get('data').paid"),
            Computed("offset", "(get('data'), 1)")
        ], new JintExpressionEvaluator(), diagnostics, nested);

        Assert.Empty(diagnostics);
        Assert.Equal(2, row.GetProperty("writer").GetInt32());
        Assert.Equal(2, row.GetProperty("amount").GetInt32());
        Assert.Equal(2, row.GetProperty("reader").GetInt32());
        Assert.Equal(2, row.GetProperty("data").GetProperty("paid").GetInt32());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Issue2358_UnrelatedEditDoesNotMoveWriterBehindReader(bool nested)
    {
        var diagnostics = new List<ResolutionDiagnostic>();
        var row = ResolveFields([
            Computed("data", "({value: 0, paid: 0, other: 0})", "complex"),
            Computed("writer", "get('data').paid = get ('amount')"),
            Computed("reader", "get('data').paid"),
            Computed("edit", "get('data').other = 1"),
            Computed("amount", "get('data').value + 1")
        ], new JintExpressionEvaluator(), diagnostics, nested);

        Assert.Empty(diagnostics);
        Assert.Equal(1, row.GetProperty("reader").GetInt32());
        Assert.Equal(1, row.GetProperty("data").GetProperty("other").GetInt32());
    }

    [Theory]
    [InlineData(32)]
    [InlineData(80)]
    public void Issue2358_ChainWithATailWriteEvaluatesInLinearTime(int length)
    {
        const string write = "get('data').value += 1";
        var fields = Enumerable.Range(0, length).Select(i => Computed($"f{i}", i == length - 1
                ? write : $"(get('data'), get ('f{i + 1}') ?? 1)"))
            .Prepend(Computed("data", "({value: 0})", "complex"))
            .ToList();
        var diagnostics = new List<ResolutionDiagnostic>();
        var evaluator = new CountingEvaluator();
        var row = ResolveFields(fields, evaluator, diagnostics, nested: false);

        Assert.Empty(diagnostics);
        foreach (var field in fields.Skip(1))
            Assert.Equal(1, row.GetProperty(field.Key).GetInt32());
        Assert.Equal(1, row.GetProperty("data").GetProperty("value").GetInt32());
        var calls = evaluator.Expressions.Count;
        var tailCalls = evaluator.Expressions.Count(expression => expression == write);
        output.WriteLine($"Jint calls for {length} fields: {calls} (tail: {tailCalls})");
        // Один проход до записи, повторный проход с готовым хвостом и по одному
        // перезапуску отложенных формул. Пробное увеличение откатывается.
        Assert.InRange(calls, length + 1, 3 * length + 1);
        Assert.InRange(tailCalls, 1, 2);
    }
}
