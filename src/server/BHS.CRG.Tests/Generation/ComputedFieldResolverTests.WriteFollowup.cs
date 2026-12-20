using BHS.CRG.Application.Generation;
using BHS.CRG.Application.Schema;
using BHS.CRG.Infrastructure.Generation;

namespace BHS.CRG.Tests.Generation;

public partial class ComputedFieldResolverTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Issue2358_WrappedAliasSwitchesBetweenEqualSharedObjects(bool nested)
    {
        var diagnostics = new List<ResolutionDiagnostic>();
        var row = ResolveFields([
            Computed("state", "({flag:0})", "complex"),
            Computed("left", "({value:0})", "complex"),
            Computed("right", "({value:0})", "complex"),
            Computed("writer", "(get ('alias').child.value += 1, get('state').flag=1)"),
            Computed("alias", "({child:get('state').flag === 0 ? get('left') : get('right')})", "complex")
        ], new JintExpressionEvaluator(), diagnostics, nested);

        Assert.Empty(diagnostics);
        Assert.Equal(1, row.GetProperty("left").GetProperty("value").GetInt32());
        Assert.Equal(0, row.GetProperty("right").GetProperty("value").GetInt32());
        Assert.Equal(0, row.GetProperty("alias").GetProperty("child").GetProperty("value").GetInt32());
    }

    [Theory]
    [InlineData(false, "get('data').paid = get ('alias').value", "get('data')")]
    [InlineData(true, "get('data').paid = get ('alias').value", "get('data')")]
    [InlineData(false, "(get('data').paid = get ('alias').value, 0)", "get('data')")]
    [InlineData(true, "(get('data').paid = get ('alias').value, 0)", "get('data')")]
    [InlineData(false, "(get('data').paid = get ('alias').child.value, get('data'))", "({child:get('data')})")]
    [InlineData(true, "(get('data').paid = get ('alias').child.value, get('data'))", "({child:get('data')})")]
    public void Issue2358_UnreadAliasPropertyDoesNotDelayTheWriter(bool nested, string writer, string alias)
    {
        var diagnostics = new List<ResolutionDiagnostic>();
        var row = ResolveFields([
            Computed("data", "({value:1,paid:0,other:0})", "complex"),
            Computed("writer", writer, "complex"),
            Computed("reader", "get('data').paid"),
            Computed("edit", "get('data').other=1"),
            Computed("alias", alias, "complex")
        ], new JintExpressionEvaluator(), diagnostics, nested);

        Assert.Empty(diagnostics);
        Assert.Equal(1, row.GetProperty("reader").GetInt32());
        Assert.Equal(1, row.GetProperty("data").GetProperty("paid").GetInt32());
        Assert.Equal(1, row.GetProperty("data").GetProperty("other").GetInt32());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Issue2358_ChangedSharedAliasCanChangeOnlyTheWrite(bool nested)
    {
        var diagnostics = new List<ResolutionDiagnostic>();
        var row = ResolveFields([
            Computed("data", "({value:0,paid:0})", "complex"),
            Computed("writer", "(get('data').paid = (get ('alias')?.value ?? 1) + 1, 0)"),
            Computed("edit", "get('data').value = 1"),
            Computed("alias", "get('data')", "complex"),
            Computed("reader", "get('data').paid")
        ], new JintExpressionEvaluator(), diagnostics, nested);

        Assert.Empty(diagnostics);
        Assert.Equal(0, row.GetProperty("writer").GetInt32());
        Assert.Equal(2, row.GetProperty("reader").GetInt32());
        Assert.Equal(2, row.GetProperty("data").GetProperty("paid").GetInt32());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Issue2358_InterveningEditCanReadTheSameProvisionalInput(bool nested)
    {
        var diagnostics = new List<ResolutionDiagnostic>();
        var row = ResolveFields([
            Computed("data", "({value:0,paid:0})", "complex"),
            Computed("writer", "get('data').paid = get ('amount') ?? 2"),
            Computed("edit", "(get ('amount'), get('data').value=1)"),
            Computed("amount", "get('data').value+1"),
            Computed("reader", "get('data').paid")
        ], new JintExpressionEvaluator(), diagnostics, nested);

        Assert.Empty(diagnostics);
        foreach (var name in new[] { "writer", "amount", "reader" })
            Assert.Equal(2, row.GetProperty(name).GetInt32());
        Assert.Equal(2, row.GetProperty("data").GetProperty("paid").GetInt32());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Issue2358_InterveningTrialCanReadAnEarlierWriterOnce(bool nested)
    {
        var diagnostics = new List<ResolutionDiagnostic>();
        var row = ResolveFields([
            Computed("data", "({a:0,b:0,paid:0})", "complex"),
            Computed("writer", "get('data').paid = get ('amount') ?? 2"),
            Computed("editA", "get('data').a += 1"),
            Computed("editB", "get('data').b = get ('editA')"),
            Computed("amount", "get('data').a && get('data').b ? 2 : 1"),
            Computed("reader", "get('data').paid")
        ], new JintExpressionEvaluator(), diagnostics, nested);

        Assert.Empty(diagnostics);
        foreach (var name in new[] { "writer", "amount", "reader" })
            Assert.Equal(2, row.GetProperty(name).GetInt32());
        var data = row.GetProperty("data");
        Assert.Equal(1, data.GetProperty("a").GetInt32());
        Assert.Equal(1, data.GetProperty("b").GetInt32());
        Assert.Equal(2, data.GetProperty("paid").GetInt32());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Issue2358_PureCandidateAwaitsItsFinalInputDuringTrial(bool nested)
    {
        var diagnostics = new List<ResolutionDiagnostic>();
        var row = ResolveFields([
            Computed("data", "({flag:0,other:0,paid:0})", "complex"),
            Computed("writer", "get('data').paid = get ('amount') ?? 2"),
            Computed("pure", "(get('data'), get ('flag'))"),
            Computed("editFlag", "get('data').flag=1"),
            Computed("edit", "get('data').other=get ('pure')"),
            Computed("flag", "get('data').flag"),
            Computed("amount", "get('data').other ? 2 : 1"),
            Computed("reader", "get('data').paid")
        ], new JintExpressionEvaluator(), diagnostics, nested);

        Assert.Empty(diagnostics);
        Assert.Equal(1, row.GetProperty("pure").GetInt32());
        foreach (var name in new[] { "writer", "amount", "reader" })
            Assert.Equal(2, row.GetProperty(name).GetInt32());
        Assert.Equal(2, row.GetProperty("data").GetProperty("paid").GetInt32());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Issue2358_EscapedProvisionalObjectAndPublishedObjectStayDistinct(bool nested)
    {
        var diagnostics = new List<ResolutionDiagnostic>();
        var row = ResolveFields([
            Computed("data", "({old:null,flip:0})", "complex"),
            Computed("save", "(get('data').old=get ('item'), 0)"),
            Computed("item", "(get('data'), ({value:1}))", "complex"),
            Computed("writer", "(get('data'), ++get ('alias').value)"),
            Computed("edit", "get('data').flip=1"),
            Computed("alias", "get('data').flip === 0 ? get('data').old : get('item')", "complex"),
            Computed("reader", "get('data').old.value"),
            Computed("distinct", "get('data').old === get('item') ? 0 : 1")
        ], new JintExpressionEvaluator(), diagnostics, nested);

        Assert.Empty(diagnostics);
        Assert.Equal(1, row.GetProperty("distinct").GetInt32());
        Assert.Equal(1, row.GetProperty("reader").GetInt32());
        Assert.Equal(1, row.GetProperty("data").GetProperty("old").GetProperty("value").GetInt32());
        Assert.Equal(2, row.GetProperty("item").GetProperty("value").GetInt32());
        Assert.Equal(2, row.GetProperty("alias").GetProperty("value").GetInt32());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Issue2358_TrialDoesNotPublishWriterBeforeItsInterveningEdit(bool nested)
    {
        var diagnostics = new List<ResolutionDiagnostic>();
        var row = ResolveFields([
            Computed("data", "({v:0,c:0,k:0,paid:0})", "complex"),
            Computed("writer", "get('data').paid=get ('amount') ?? 2"),
            Computed("early", "get('data').c=get ('coefficient') ?? 1"),
            Computed("edit", "get('data').v=1"),
            Computed("later", "get('data').k=get ('early')"),
            Computed("coefficient", "get('data').v+1"),
            Computed("amount", "get('data').k === 2 ? 2 : 1"),
            Computed("reader", "get('data').paid")
        ], new JintExpressionEvaluator(), diagnostics, nested);

        Assert.Empty(diagnostics);
        foreach (var name in new[] { "writer", "early", "later", "amount", "reader" })
            Assert.Equal(2, row.GetProperty(name).GetInt32());
        Assert.Equal(2, row.GetProperty("data").GetProperty("paid").GetInt32());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Issue2358_StableLateCoefficientDoesNotDelayAnEarlierWrite(bool nested, bool changesAmount)
    {
        var diagnostics = new List<ResolutionDiagnostic>();
        var edit = changesAmount ? "get('data').v=get('data').c===0?0:1"
            : "get('data').v=get('data').c===0?1:0";
        var row = ResolveFields([
            Computed("data", "({c:0,v:0,paid:0})", "complex"),
            Computed("writer", "get('data').paid=get ('amount') ?? 2"),
            Computed("reader", "get('data').paid"),
            Computed("early", "get('data').c=get ('coefficient')"),
            Computed("edit", edit),
            Computed("coefficient", "(get('data'),1)"),
            Computed("amount", "get('data').v ? 2 : 1")
        ], new JintExpressionEvaluator(), diagnostics, nested);

        Assert.Empty(diagnostics);
        var expected = changesAmount ? 2 : 1;
        Assert.Equal(expected, row.GetProperty("writer").GetInt32());
        Assert.Equal(expected, row.GetProperty("amount").GetInt32());
        Assert.Equal(expected, row.GetProperty("data").GetProperty("paid").GetInt32());
        if (!changesAmount) Assert.Equal(1, row.GetProperty("reader").GetInt32());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Issue2358_TemporaryInputChangeInvalidatesEarlyWrite(bool nested)
    {
        var diagnostics = new List<ResolutionDiagnostic>();
        var row = ResolveFields([
            Computed("data", "({v:0,c:0,k:0,paid:0})", "complex"),
            Computed("writer", "get('data').paid=get ('amount') ?? 2"),
            Computed("early", "get('data').c=get ('coefficient')"),
            Computed("up", "get('data').v=1"),
            Computed("sink", "get('data').k=(get('data').c===0?1:0)"),
            Computed("down", "get('data').v=0"),
            Computed("coefficient", "get('data').v+1"),
            Computed("amount", "get('data').k?2:1"),
            Computed("reader", "get('data').paid")
        ], new JintExpressionEvaluator(), diagnostics, nested);

        Assert.Empty(diagnostics);
        Assert.Equal(1, row.GetProperty("coefficient").GetInt32());
        Assert.Equal(1, row.GetProperty("sink").GetInt32());
        foreach (var name in new[] { "writer", "amount", "reader" })
            Assert.Equal(2, row.GetProperty(name).GetInt32());
        Assert.Equal(2, row.GetProperty("data").GetProperty("paid").GetInt32());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Issue2358_RetriedWriterCanStopReadingTheChangedInput(bool nested)
    {
        var diagnostics = new List<ResolutionDiagnostic>();
        var row = ResolveFields([
            Computed("data", "({c:0,v:0,k:0,paid:0})", "complex"),
            Computed("writer", "get('data').paid=get ('amount') ?? 2"),
            Computed("reader", "get('data').paid"),
            Computed("early", "get('data').c=(get('data').v ? 2 : get ('coefficient'))"),
            Computed("edit", "get('data').v=1"),
            Computed("sink", "get('data').k=(get('data').c===2 ? 1 : 0)"),
            Computed("coefficient", "get('data').v+1"),
            Computed("amount", "get('data').k?2:1")
        ], new JintExpressionEvaluator(), diagnostics, nested);

        Assert.Empty(diagnostics);
        Assert.Equal(2, row.GetProperty("early").GetInt32());
        Assert.Equal(1, row.GetProperty("sink").GetInt32());
        Assert.Equal(2, row.GetProperty("amount").GetInt32());
        Assert.Equal(2, row.GetProperty("writer").GetInt32());
        Assert.Equal(2, row.GetProperty("data").GetProperty("paid").GetInt32());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Issue2358_FollowingEditCanDependOnTheEarlyWrite(bool nested, bool indirect)
    {
        var fields = new List<SchemaFieldInfo>
        {
            Computed("data", "({v:0,c:0,k:0,enabled:0,paid:0})", "complex"),
            Computed("writer", "get('data').paid=get ('amount')??2"),
            Computed("early", "get('data').c=get ('coefficient')")
        };
        if (indirect)
            fields.Add(Computed("enable", "get('data').enabled=get('data').c"));
        var condition = indirect ? "enabled" : "c";
        fields.AddRange([
            Computed("up", $"get('data').v=get('data').{condition}===0?0:1"),
            Computed("sink", "get('data').k=get('data').v"),
            Computed("down", "get('data').v=0"),
            Computed("coefficient", "get('data').v+1"),
            Computed("amount", "get('data').k?2:1"),
            Computed("reader", "get('data').paid")
        ]);
        var diagnostics = new List<ResolutionDiagnostic>();
        var row = ResolveFields(fields, new JintExpressionEvaluator(), diagnostics, nested);

        Assert.Empty(diagnostics);
        foreach (var name in new[] { "writer", "amount", "reader" })
            Assert.Equal(2, row.GetProperty(name).GetInt32());
        Assert.Equal(1, row.GetProperty("coefficient").GetInt32());
        var data = row.GetProperty("data");
        Assert.Equal(2, data.GetProperty("paid").GetInt32());
        Assert.Equal(1, data.GetProperty("c").GetInt32());
        Assert.Equal(1, data.GetProperty("k").GetInt32());
        Assert.Equal(0, data.GetProperty("v").GetInt32());
    }

    [Theory]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(32)]
    [InlineData(64)]
    public void Issue2358_IndependentWaitsDoNotReevaluateTheWholeQueue(int length)
    {
        var properties = Enumerable.Range(0, length).Select(i => $"v{i}:0,c{i}:0");
        var fields = new List<SchemaFieldInfo>
        {
            Computed("data", "({paid:0," + string.Join(",", properties) + "})", "complex"),
            Computed("writer", "get('data').paid=get ('amount')")
        };
        for (var i = 0; i < length; i++)
        {
            fields.Add(Computed($"w{i}", $"get('data').c{i}=get ('coef{i}')"));
            fields.Add(Computed($"up{i}", $"get('data').v{i}=1"));
            fields.Add(Computed($"down{i}", $"get('data').v{i}=0"));
            fields.Add(Computed($"coef{i}", $"get('data').v{i}+1"));
        }
        fields.Add(Computed("amount", "(get('data'),1)"));
        fields.Add(Computed("reader", "get('data').paid"));
        var diagnostics = new List<ResolutionDiagnostic>();
        var evaluator = new CountingEvaluator();
        var row = ResolveFields(fields, evaluator, diagnostics, nested: false);
        var firstEditCalls = evaluator.Expressions.Count(expression => expression == "get('data').v0=1");
        output.WriteLine($"Jint calls for {length} independent waits: {evaluator.Expressions.Count} (first edit: {firstEditCalls})");

        Assert.Empty(diagnostics);
        var data = row.GetProperty("data");
        Assert.Equal(1, data.GetProperty("paid").GetInt32());
        foreach (var name in new[] { "writer", "amount", "reader" })
            Assert.Equal(1, row.GetProperty(name).GetInt32());
        for (var i = 0; i < length; i++)
        {
            Assert.Equal(1, row.GetProperty($"w{i}").GetInt32());
            Assert.Equal(1, row.GetProperty($"coef{i}").GetInt32());
            Assert.Equal(1, data.GetProperty($"c{i}").GetInt32());
            Assert.Equal(0, data.GetProperty($"v{i}").GetInt32());
        }
        Assert.InRange(evaluator.Expressions.Count, fields.Count, 56 * length + 20);
        Assert.InRange(firstEditCalls, 1, 12);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Issue2358_RecreatedProvisionalSourceKeepsReaderAfterWriter(bool nested)
    {
        var diagnostics = new List<ResolutionDiagnostic>();
        var row = ResolveFields([
            Computed("data", "({paid:0,other:0})", "complex"),
            Computed("writer", "get('data').paid = get ('alias').child.value"),
            Computed("reader", "get('data').paid"),
            Computed("edit", "get('data').other=1"),
            Computed("alias", "(get('data'), ({child:get ('item')}))", "complex"),
            Computed("item", "(get('data'), ({value:1}))", "complex")
        ], new JintExpressionEvaluator(), diagnostics, nested);

        Assert.Empty(diagnostics);
        Assert.Equal(1, row.GetProperty("reader").GetInt32());
        Assert.Equal(1, row.GetProperty("data").GetProperty("paid").GetInt32());
        Assert.Equal(1, row.GetProperty("alias").GetProperty("child").GetProperty("value").GetInt32());
    }

    [Fact]
    public void Issue2358_ProvisionalLinksToDifferentPathsStayDistinct()
    {
        var diagnostics = new List<ResolutionDiagnostic>();
        var row = ResolveFields([
            Computed("data", "({flag:0})", "complex"),
            Computed("writer", "(get ('alias').child.value += 1, get('data').flag=1)"),
            Computed("alias", "({child:get('data').flag === 0 ? get ('item').left : get ('item').right})", "complex"),
            Computed("item", "(get('data'), ({left:{value:0},right:{value:0}}))", "complex")
        ], new JintExpressionEvaluator(), diagnostics, nested: false);

        Assert.Empty(diagnostics);
        Assert.Equal(0, row.GetProperty("alias").GetProperty("child").GetProperty("value").GetInt32());
        Assert.Equal(0, row.GetProperty("item").GetProperty("right").GetProperty("value").GetInt32());
    }

    [Fact]
    public void Issue2358_GroupRechecksEarlierReaderAfterAWriteChangesItsBranch()
    {
        var diagnostics = new List<ResolutionDiagnostic>();
        var row = ResolveFields([
            Computed("data", "({value:0,ready:0,out:0})", "complex"),
            Computed("w0", "get('data').p0=get ('amount')"),
            Computed("reader", "get('data').ready ? get('data').out : get ('wLast')"),
            Computed("edit", "get('data').ready=1"),
            Computed("late", "get('data').out=1"),
            Computed("wLast", "get('data').last=get ('amount')"),
            Computed("amount", "get('data').value+1")
        ], new JintExpressionEvaluator(), diagnostics, nested: false);

        Assert.Empty(diagnostics);
        Assert.Equal(0, row.GetProperty("reader").GetInt32());
        Assert.Equal(1, row.GetProperty("data").GetProperty("out").GetInt32());
    }

    [Theory]
    [InlineData(32, true)]
    [InlineData(32, false)]
    [InlineData(80, true)]
    [InlineData(80, false)]
    public void Issue2358_AReaderOfTheLastWriterDoesNotRetryTheGroup(int length, bool readerBeforeLastWriter)
    {
        var fields = Enumerable.Range(0, length)
            .Select(i => Computed($"w{i}", $"get('data').p{i} = get ('amount')"))
            .Prepend(Computed("data", "({value:0})", "complex"))
            .Append(Computed("amount", "get('data').value+1"))
            .ToList();
        var readerIndex = readerBeforeLastWriter ? length / 2 + 1 : length + 1;
        fields.Insert(readerIndex, Computed("reader", $"(get('data'), get ('w{length - 1}'))"));
        var diagnostics = new List<ResolutionDiagnostic>();
        var evaluator = new CountingEvaluator();
        var row = ResolveFields(fields, evaluator, diagnostics, nested: false);

        Assert.Empty(diagnostics);
        Assert.Equal(1, row.GetProperty("reader").GetInt32());
        for (var i = 0; i < length; i++)
            Assert.Equal(1, row.GetProperty("data").GetProperty($"p{i}").GetInt32());
        output.WriteLine($"Jint calls for {length} writers with a dependent reader (before last writer: {readerBeforeLastWriter}): {evaluator.Expressions.Count}");
        Assert.InRange(evaluator.Expressions.Count, fields.Count, 4 * length + 2);
    }

    [Theory]
    [InlineData(32, false, false)]
    [InlineData(80, false, false)]
    [InlineData(32, true, false)]
    [InlineData(80, true, false)]
    [InlineData(32, true, true)]
    [InlineData(80, true, true)]
    public void Issue2358_MiddleReaderCanWaitBeyondTheGroup(int length, bool writes, bool readsLastWriter)
    {
        var increment = readsLastWriter ? $"get ('w{length - 1}')" : "1";
        var marker = writes ? $"get('data').marker += {increment}" : "(get('data'),10)";
        var fields = Enumerable.Range(0, length)
            .Select(i => Computed($"w{i}", $"get('data').p{i}=get ('amount')"))
            .Prepend(Computed("data", "({value:0,marker:0})", "complex"))
            .Append(Computed("amount", "get('data').value+1"))
            .Append(Computed("marker", marker))
            .ToList();
        fields.Insert(length / 2 + 1, Computed("reader", "(get('data'),get ('marker'))"));
        var diagnostics = new List<ResolutionDiagnostic>();
        var evaluator = new CountingEvaluator();
        var row = ResolveFields(fields, evaluator, diagnostics, nested: false);

        Assert.Empty(diagnostics);
        Assert.Equal(writes ? 1 : 10, row.GetProperty("reader").GetInt32());
        var data = row.GetProperty("data");
        Assert.Equal(writes ? 1 : 0, data.GetProperty("marker").GetInt32());
        for (var i = 0; i < length; i++)
            Assert.Equal(1, data.GetProperty($"p{i}").GetInt32());
        output.WriteLine($"Jint calls for {length} writers with an external dependency "
            + $"(writes: {writes}, reads last writer: {readsLastWriter}): {evaluator.Expressions.Count}");
        Assert.InRange(evaluator.Expressions.Count, fields.Count, 5 * length + 8);
    }

    [Fact]
    public void Issue2358_DeepContextualBranchCommitsWithoutAFalseCycle()
    {
        const int length = 512;
        var fields = Enumerable.Range(0, length)
            .Select(i => Computed($"link{i}", $"(get('data'), get ('link{i+1}'))"))
            .Prepend(Computed("a", "(get('data').value=1, get ('link0'))"))
            .Prepend(Computed("data", "({value:0,updated:0})", "complex"))
            .Append(Computed($"link{length}",
                "get('data').value === 0 ? get ('a') : (get('data').updated += 1)"))
            .ToList();
        var diagnostics = new List<ResolutionDiagnostic>();
        var row = ResolveFields(fields, new JintExpressionEvaluator(), diagnostics, nested: false);

        Assert.Empty(diagnostics);
        Assert.Equal(1, row.GetProperty("a").GetInt32());
        foreach (var field in fields.Skip(2))
            Assert.Equal(1, row.GetProperty(field.Key).GetInt32());
        Assert.Equal(1, row.GetProperty("data").GetProperty("value").GetInt32());
        Assert.Equal(1, row.GetProperty("data").GetProperty("updated").GetInt32());
    }
}
