using System.Text.Json;
using System.Text.Json.Nodes;

namespace BHS.CRG.Application.Documents;

public static class ClosedDocumentTypeDefinitionEdit
{
    public static bool Allows(JsonElement before, JsonElement after) =>
        HasValidTitles(after) && JsonNode.DeepEquals(Definition(before), Definition(after));

    // У опущенной или пустой подписи при проекции есть запасное значение из объявления.
    // Остальные виды JSON не могут быть прочитаны как строка.
    private static bool HasValidTitles(JsonElement schema) =>
        schema.ValueKind != JsonValueKind.Object
        || !schema.TryGetProperty("fields", out var fields)
        || fields.ValueKind != JsonValueKind.Array
        || fields.EnumerateArray().All(field => field.ValueKind != JsonValueKind.Object
            || !field.TryGetProperty("title", out var title)
            || title.ValueKind is JsonValueKind.String or JsonValueKind.Null);

    private static JsonNode? Definition(JsonElement schema)
    {
        var definition = JsonNode.Parse(schema.GetRawText());
        if (definition is not JsonObject root) return definition;

        root.Remove("typstRenders");
        if (root["fields"] is JsonArray fields)
            foreach (var field in fields.OfType<JsonObject>())
                field.Remove("title");

        return root;
    }
}
