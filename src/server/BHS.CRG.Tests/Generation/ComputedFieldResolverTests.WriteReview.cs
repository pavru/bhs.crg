using BHS.CRG.Application.Generation;
using BHS.CRG.Infrastructure.Generation;

namespace BHS.CRG.Tests.Generation;

public partial class ComputedFieldResolverTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Issue2358_UnchangedObjectInputsPreserveWrittenValue(bool nested)
    {
        var diagnostics = new List<ResolutionDiagnostic>();
        var row = ResolveFields([
            Computed("data", "({quantity:5,other:0})", "complex"),
            Computed("writer", "(get ('copy').value += 1, get('data').other = 1)"),
            Computed("copy", "({value:get('data').quantity})", "complex")
        ], new JintExpressionEvaluator(), diagnostics, nested);

        Assert.Empty(diagnostics);
        Assert.Equal(6, row.GetProperty("copy").GetProperty("value").GetInt32());
        Assert.Equal(1, row.GetProperty("data").GetProperty("other").GetInt32());
    }

    [Fact]
    public void Issue2358_ConditionalAliasCanSwitchBetweenEqualObjects()
    {
        var diagnostics = new List<ResolutionDiagnostic>();
        var row = ResolveFields([
            Computed("state", "({flag:0})", "complex"),
            Computed("left", "({value:0})", "complex"),
            Computed("right", "({value:0})", "complex"),
            Computed("writer", "(get ('alias').value += 1, get('state').flag = 1)"),
            Computed("alias", "get('state').flag === 0 ? get('left') : get('right')", "complex")
        ], new JintExpressionEvaluator(), diagnostics, nested: false);

        Assert.Empty(diagnostics);
        Assert.Equal(1, row.GetProperty("left").GetProperty("value").GetInt32());
        Assert.Equal(0, row.GetProperty("right").GetProperty("value").GetInt32());
        Assert.Equal(0, row.GetProperty("alias").GetProperty("value").GetInt32());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Issue2358_SharedNestedWriterRunsOnce(bool nested)
    {
        var diagnostics = new List<ResolutionDiagnostic>();
        var row = ResolveFields([
            Computed("data", "({value:0,updated:0})", "complex"),
            Computed("a", "(get('data').value=1, get ('b'), get ('c'))"),
            Computed("b", "get('data').value===0 ? (get ('a') ?? 2) : (get('data').updated += 1)"),
            Computed("c", "(get('data'), get ('b'))")
        ], new JintExpressionEvaluator(), diagnostics, nested);

        Assert.Empty(diagnostics);
        foreach (var name in new[] { "a", "b", "c" })
            Assert.Equal(1, row.GetProperty(name).GetInt32());
        Assert.Equal(1, row.GetProperty("data").GetProperty("updated").GetInt32());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Issue2358_NestedWriterSeesObjectCreatedBeforeGet(bool nested)
    {
        var diagnostics = new List<ResolutionDiagnostic>();
        var row = ResolveFields([
            Computed("data", "({child:null,updated:0})", "complex"),
            Computed("a", "(get('data').child={value:1}, get ('b') ?? 1)"),
            Computed("b", "get('data').child===null ? (get ('a') ?? 2) : (get('data').updated=1)")
        ], new JintExpressionEvaluator(), diagnostics, nested);

        Assert.Empty(diagnostics);
        Assert.Equal(1, row.GetProperty("a").GetInt32());
        Assert.Equal(1, row.GetProperty("b").GetInt32());
        Assert.Equal(1, row.GetProperty("data").GetProperty("child").GetProperty("value").GetInt32());
        Assert.Equal(1, row.GetProperty("data").GetProperty("updated").GetInt32());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Issue2358_EquivalentCompositeInputKeepsReaderAfterWriter(bool nested)
    {
        var diagnostics = new List<ResolutionDiagnostic>();
        var row = ResolveFields([
            Computed("data", "({value:0,paid:0,other:0})", "complex"),
            Computed("writer", "get('data').paid = get ('amount').value"),
            Computed("reader", "get('data').paid"),
            Computed("edit", "get('data').other = 1"),
            Computed("amount", "({value:get('data').value+1})", "complex")
        ], new JintExpressionEvaluator(), diagnostics, nested);

        Assert.Empty(diagnostics);
        Assert.Equal(1, row.GetProperty("reader").GetInt32());
        Assert.Equal(1, row.GetProperty("data").GetProperty("paid").GetInt32());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Issue2358_SameAliasCanCarryChangedContent(bool nested)
    {
        var diagnostics = new List<ResolutionDiagnostic>();
        var row = ResolveFields([
            Computed("data", "({value:0,paid:0})", "complex"),
            Computed("writer", "get('data').paid = (get ('alias')?.value ?? 1) + 1"),
            Computed("edit", "get('data').value = 1"),
            Computed("alias", "get('data')", "complex"),
            Computed("reader", "get('data').paid")
        ], new JintExpressionEvaluator(), diagnostics, nested);

        Assert.Empty(diagnostics);
        Assert.Equal(2, row.GetProperty("writer").GetInt32());
        Assert.Equal(2, row.GetProperty("reader").GetInt32());
        Assert.Equal(2, row.GetProperty("data").GetProperty("paid").GetInt32());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Issue2358_EquivalentErrorKeepsReaderAfterWriter(bool nested)
    {
        var diagnostics = new List<ResolutionDiagnostic>();
        var row = ResolveFields([
            Computed("data", "({value:0,flag:0})", "complex"),
            Computed("writer", "get('data').value = get ('amount') ?? 1"),
            Computed("reader", "get('data').value"),
            Computed("edit", "get('data').flag = 1"),
            Computed("amount", "get('data'); throw new Error('constant');")
        ], new JintExpressionEvaluator(), diagnostics, nested);

        Assert.Equal("computed-error", Assert.Single(diagnostics).Code);
        Assert.Equal(1, row.GetProperty("reader").GetInt32());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Issue2358_InterveningWritesAreCheckedTogether(bool nested)
    {
        var diagnostics = new List<ResolutionDiagnostic>();
        var row = ResolveFields([
            Computed("data", "({a:0,b:0,paid:0})", "complex"),
            Computed("writer", "get('data').paid = get ('amount') ?? 2"),
            Computed("editA", "get('data').a=1"),
            Computed("editB", "get('data').b=1"),
            Computed("amount", "get('data').a && get('data').b ? 2 : 1"),
            Computed("reader", "get('data').paid")
        ], new JintExpressionEvaluator(), diagnostics, nested);

        Assert.Empty(diagnostics);
        Assert.Equal(2, row.GetProperty("writer").GetInt32());
        Assert.Equal(2, row.GetProperty("amount").GetInt32());
        Assert.Equal(2, row.GetProperty("reader").GetInt32());
        Assert.Equal(2, row.GetProperty("data").GetProperty("paid").GetInt32());
    }

    [Theory]
    [InlineData(32, false)]
    [InlineData(32, true)]
    [InlineData(80, false)]
    [InlineData(80, true)]
    public void Issue2358_AdjacentWritersReuseVerifiedScalarInput(int length, bool withReader)
    {
        var fields = Enumerable.Range(0, length)
            .Select(i => Computed($"w{i}", $"get('data').p{i} = get ('amount')"))
            .Prepend(Computed("data", "({value:0})", "complex"))
            .Append(Computed("amount", "get('data').value+1"))
            .ToList();
        if (withReader)
            fields.Insert(length / 2 + 1, Computed("reader", "get('data').p0 - (get('data').p" + (length - 1) + " ?? 0)"));
        var diagnostics = new List<ResolutionDiagnostic>();
        var evaluator = new CountingEvaluator();
        var row = ResolveFields(fields, evaluator, diagnostics, nested: false);

        Assert.Empty(diagnostics);
        for (var i = 0; i < length; i++)
        {
            Assert.Equal(1, row.GetProperty($"w{i}").GetInt32());
            Assert.Equal(1, row.GetProperty("data").GetProperty($"p{i}").GetInt32());
        }
        if (withReader) Assert.Equal(1, row.GetProperty("reader").GetInt32());
        output.WriteLine($"Jint calls for {length} writers (reader: {withReader}): {evaluator.Expressions.Count}");
        Assert.InRange(evaluator.Expressions.Count, fields.Count, 4 * length + 2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Issue2358_UnfinishedContextualGroupRollsBackEveryWrite(bool nested)
    {
        var diagnostics = new List<ResolutionDiagnostic>();
        var row = ResolveFields([
            Computed("data", "({value:0,updated:0})", "complex"),
            Computed("a", "(get('data').value=1, get ('b'), get ('a'))"),
            Computed("b", "get('data').value===0 ? get ('a') : (get('data').updated += 1)"),
            Computed("reader", "get('data').updated")
        ], new JintExpressionEvaluator(), diagnostics, nested);

        Assert.Equal(2, diagnostics.Count);
        Assert.All(diagnostics, diagnostic => Assert.Equal("computed-cycle", diagnostic.Code));
        Assert.Equal(0, row.GetProperty("reader").GetInt32());
        Assert.Equal(0, row.GetProperty("data").GetProperty("value").GetInt32());
        Assert.Equal(0, row.GetProperty("data").GetProperty("updated").GetInt32());
    }
}
