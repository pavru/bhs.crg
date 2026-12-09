using System.Text.Json;
using System.Text.Json.Nodes;

namespace BHS.CRG.Application.Documents;

public static class ClosedDocumentTypeDefinitionEdit
{
    public static bool Allows(JsonElement before, JsonElement after) =>
        JsonNode.DeepEquals(Definition(before), Definition(after));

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
