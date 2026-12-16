using System.Text.Json;
using BHS.CRG.Application.Generation;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Infrastructure.Generation;

namespace BHS.CRG.Tests.Generation;

public partial class ComputedFieldResolverTests
{
    [Theory]
    [InlineData("({value: 0})", "get('data').value++; get('data').value", 1, false)]
    [InlineData("({value: 0})", "get('data').value = 0 / 0; 7", 7, true)]
    [InlineData("({value: 0 / 0})", "7", 7, true)]
    public void ResolveTree_SerializesFinalNestedComputedValue(string data, string expression, int expected, bool invalid)
    {
        var diagnostics = new List<ResolutionDiagnostic>();
        var row = ResolveRow([Computed("data", data, "complex"), Computed("a", expression)],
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

    [Theory]
    [InlineData("({value: 0 / 0})", "get('data').value = 1", "complex")]
    [InlineData("[{value: 0 / 0}]", "get('data')[0].value = 1", "array")]
    public void ResolveTree_NeighborCanNormalizeAnIntermediateObject(string data, string expression, string type)
    {
        var diagnostics = new List<ResolutionDiagnostic>();
        var row = ResolveRow([Computed("data", data, type), Computed("a", expression)],
            new JintExpressionEvaluator(), diagnostics);

        Assert.Empty(diagnostics);
        Assert.Equal(1, row.GetProperty("a").GetInt32());
        var stored = row.GetProperty("data");
        if (stored.ValueKind == JsonValueKind.Array) stored = stored[0];
        Assert.Equal(1, stored.GetProperty("value").GetInt32());
    }

    [Theory]
    [InlineData("(get('data'), get ('edit') ?? 1)", false)]
    [InlineData("(get('data'), get ('edit') ?? 1)", true)]
    [InlineData("const read = get; get('data'); read('edit')", false)]
    [InlineData("get('data'); this.get ('edit')", true)]
    public void DynamicDependencyKeepsIndependentReaderAheadOfMutation(string expression, bool nested)
    {
        var diagnostics = new List<ResolutionDiagnostic>();
        var fields = new[]
        {
            Computed("data", "({value: 0})", "complex"),
            Computed("trigger", expression),
            Computed("reader", "get('data').value"),
            Computed("edit", "get('data').value = 1")
        };
        var row = ResolveFields(fields, new JintExpressionEvaluator(), diagnostics, nested);

        Assert.Empty(diagnostics);
        Assert.Equal(0, row.GetProperty("reader").GetInt32());
        Assert.Equal(1, row.GetProperty("trigger").GetInt32());
        Assert.Equal(1, row.GetProperty("edit").GetInt32());
        Assert.Equal(1, row.GetProperty("data").GetProperty("value").GetInt32());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadOnlyDependencyDoesNotMoveWriterBehindIndependentReader(bool nested)
    {
        var diagnostics = new List<ResolutionDiagnostic>();
        var row = ResolveFields([
            Computed("data", "({value: 0})", "complex"),
            Computed("writer", "(get ('coefficient') ?? 1) * (get('data').value = 1)"),
            Computed("reader", "get('data').value"),
            Computed("coefficient", "(get('data'), 1)")
        ], new JintExpressionEvaluator(), diagnostics, nested);

        Assert.Empty(diagnostics);
        Assert.Equal(1, row.GetProperty("writer").GetInt32());
        Assert.Equal(1, row.GetProperty("reader").GetInt32());
        Assert.Equal(1, row.GetProperty("coefficient").GetInt32());
        Assert.Equal(1, row.GetProperty("data").GetProperty("value").GetInt32());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SharedMutationRechecksAnEarlierConditionalWait(bool nested)
    {
        var diagnostics = new List<ResolutionDiagnostic>();
        var row = ResolveFields([
            Computed("data", "({value: 0})", "complex"),
            Computed("a", "get('data').value === 0 ? (get ('b') ?? 1) : 1"),
            Computed("b", "(get('data'), get ('a') ?? 2)"),
            Computed("edit", "get('data').value = 1")
        ], new JintExpressionEvaluator(), diagnostics, nested);

        Assert.Empty(diagnostics);
        Assert.Equal(1, row.GetProperty("a").GetInt32());
        Assert.Equal(1, row.GetProperty("b").GetInt32());
        Assert.Equal(1, row.GetProperty("edit").GetInt32());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PreviewOfSharedDataDoesNotPublishAStaleFieldOrItsDependent(bool nested)
    {
        var diagnostics = new List<ResolutionDiagnostic>();
        var row = ResolveFields([
            Computed("data", "({value: 0})", "complex"),
            Computed("writer", "get('data').value = get ('sum') + 1"),
            Computed("reader", "get('data').value"),
            Computed("sum", "(get('data'), get ('value') + 2)"),
            Computed("value", "get('data').value")
        ], new JintExpressionEvaluator(), diagnostics, nested);

        Assert.Empty(diagnostics);
        Assert.Equal(3, row.GetProperty("writer").GetInt32());
        Assert.Equal(3, row.GetProperty("reader").GetInt32());
        Assert.Equal(5, row.GetProperty("sum").GetInt32());
        Assert.Equal(3, row.GetProperty("value").GetInt32());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WaitingFormulasRollBackBeforeOtherReadersAndResumeInOrder(bool nested)
    {
        var diagnostics = new List<ResolutionDiagnostic>();
        var row = ResolveFields([
            Computed("data", "({value: 0})", "complex"),
            Computed("first", "const data = get('data'); data.value++; get ('edit'); data.value"),
            Computed("second", "get('data'); get ('first') + 1"),
            Computed("reader", "get('data').value"),
            Computed("edit", "get('data').value += 10"),
            Computed("after", "get('data').value")
        ], new JintExpressionEvaluator(), diagnostics, nested);

        Assert.Empty(diagnostics);
        Assert.Equal(0, row.GetProperty("reader").GetInt32());
        Assert.Equal(10, row.GetProperty("edit").GetInt32());
        Assert.Equal(11, row.GetProperty("first").GetInt32());
        Assert.Equal(12, row.GetProperty("second").GetInt32());
        Assert.Equal(11, row.GetProperty("after").GetInt32());
        Assert.Equal(11, row.GetProperty("data").GetProperty("value").GetInt32());
    }

    private static JsonElement ResolveFields(
        IReadOnlyList<SchemaFieldInfo> fields, IExpressionEvaluator evaluator, List<ResolutionDiagnostic> diagnostics,
        bool nested)
    {
        if (nested) return ResolveRow(fields, evaluator, diagnostics);

        var ctx = new GenerationContext();
        ComputedFieldResolver.ResolveRoot(ctx, fields, evaluator, diagnostics);
        return JsonSerializer.SerializeToElement(ctx.Data);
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
                    key = f.Key, type = f.Type, typeId = f.Type is "complex" or "array" ? (Guid?)value.Id : null,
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
}
