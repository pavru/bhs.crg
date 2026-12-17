using System.Text.Json;
using BHS.CRG.Application.Generation;
using BHS.CRG.Application.Schema;
using BHS.CRG.Infrastructure.Generation;

namespace BHS.CRG.Tests.Generation;

public partial class ComputedFieldResolverTests
{
    [Theory]
    [InlineData(false, "{value:1}", "get('data').v?.value")]
    [InlineData(true, "{value:1}", "get('data').v?.value")]
    [InlineData(false, "[1]", "get('data').v?.[0]")]
    [InlineData(true, "[1]", "get('data').v?.[0]")]
    public void Issue2358_IndependentWriteCanCreateACollection(bool nested, string value, string read)
    {
        var diagnostics = new List<ResolutionDiagnostic>();
        var row = ResolveFields([
            Computed("data", "({v:null,c:0,k:0,paid:0})", "complex"),
            Computed("writer", "get('data').paid=get ('amount')??2"),
            Computed("early", "get('data').c=get ('coefficient')"),
            Computed("up", $"(get('data').v={value},1)"),
            Computed("sink", "get('data').k=(get('data').c===0?1:0)"),
            Computed("down", "get('data').v=null"),
            Computed("coefficient", $"({read}??0)+1"),
            Computed("amount", "get('data').k?2:1"),
            Computed("reader", "get('data').paid")
        ], new JintExpressionEvaluator(), diagnostics, nested);

        Assert.Empty(diagnostics);
        foreach (var name in new[] { "writer", "amount", "reader" })
            Assert.Equal(2, row.GetProperty(name).GetInt32());
        var data = row.GetProperty("data");
        Assert.Equal(2, data.GetProperty("paid").GetInt32());
        Assert.Equal(1, data.GetProperty("k").GetInt32());
        Assert.Equal(JsonValueKind.Null, data.GetProperty("v").ValueKind);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Issue2358_IndependentEffectCanHaveADependentResult(bool nested)
    {
        var diagnostics = new List<ResolutionDiagnostic>();
        var row = ResolveFields([
            Computed("data", "({v:0,c:0,k:0,paid:0})", "complex"),
            Computed("writer", "get('data').paid=get ('amount')??2"),
            Computed("early", "get('data').c=get ('coefficient')"),
            Computed("up", "(get('data').v=1,get('data').c)"),
            Computed("sink", "get('data').k=(get('data').c===0?1:0)"),
            Computed("down", "get('data').v=0"),
            Computed("coefficient", "get('data').v+1"),
            Computed("amount", "get('data').k?2:1"),
            Computed("reader", "get('data').paid")
        ], new JintExpressionEvaluator(), diagnostics, nested);

        Assert.Empty(diagnostics);
        Assert.Equal(0, row.GetProperty("up").GetInt32());
        foreach (var name in new[] { "writer", "amount", "reader" })
            Assert.Equal(2, row.GetProperty(name).GetInt32());
        Assert.Equal(2, row.GetProperty("data").GetProperty("paid").GetInt32());
    }

    [Theory]
    [InlineData(16, false)]
    [InlineData(32, false)]
    [InlineData(64, false)]
    [InlineData(16, true)]
    [InlineData(32, true)]
    [InlineData(64, true)]
    public void Issue2358_DependentChangeDoesNotReplayTheGrowingTrialSegment(int length, bool separateObject)
    {
        var fields = new List<SchemaFieldInfo>
        {
            Computed("data", "({paid:0,v:0,c:0,k:0})", "complex"),
            Computed("noise", "({x:0})", "complex"),
            Computed("writer", "get('data').paid=get ('amount')??2"),
            Computed("early", "get('data').c=get ('coefficient')"),
            Computed("up", "get('data').v=get('data').c===0?0:1")
        };
        string Edit(int index)
        {
            var expression = separateObject ? "(get('data'), get ('noise').x+=1)" : $"get('data').p{index}=1";
            return index == 0 ? $"/* first */{expression}" : expression;
        }

        for (var i = 0; i < length; i++)
            fields.Add(Computed($"p{i}", Edit(i)));
        fields.AddRange([
            Computed("down", "get('data').v=0"),
            Computed("coefficient", "get('data').v+1"),
            Computed("amount", "(get('data'),1)"),
            Computed("reader", "get('data').paid")
        ]);
        var diagnostics = new List<ResolutionDiagnostic>();
        var evaluator = new CountingEvaluator();
        var row = ResolveFields(fields, evaluator, diagnostics, nested: false);
        var firstEditCalls = evaluator.Expressions.Count(expression => expression == Edit(0));
        output.WriteLine($"Jint calls after dependent change ({length}, separate object: {separateObject}): "
            + $"{evaluator.Expressions.Count} (first edit: {firstEditCalls})");

        Assert.Empty(diagnostics);
        foreach (var name in new[] { "writer", "amount", "reader" })
            Assert.Equal(1, row.GetProperty(name).GetInt32());
        Assert.Equal(1, row.GetProperty("coefficient").GetInt32());
        var data = row.GetProperty("data");
        Assert.Equal(1, data.GetProperty("paid").GetInt32());
        Assert.Equal(1, data.GetProperty("c").GetInt32());
        Assert.Equal(0, data.GetProperty("v").GetInt32());
        if (separateObject)
            Assert.Equal(length, row.GetProperty("noise").GetProperty("x").GetInt32());
        for (var i = 0; i < length; i++)
            Assert.Equal(separateObject ? i + 1 : 1, row.GetProperty($"p{i}").GetInt32());
        Assert.InRange(evaluator.Expressions.Count, fields.Count, 14 * length + 60);
        Assert.InRange(firstEditCalls, 1, 10);
    }
}
