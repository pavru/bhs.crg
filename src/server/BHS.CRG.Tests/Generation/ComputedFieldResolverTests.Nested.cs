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
