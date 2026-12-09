using System.Text.Json;
using System.Text.Json.Nodes;

namespace BHS.CRG.Application.Documents;

internal static class ClosedDocumentTypeDefinitionEdit
{
    internal static bool Allows(JsonDocument before, JsonDocument after) =>
        JsonNode.DeepEquals(Definition(before), Definition(after));

    private static JsonNode? Definition(JsonDocument schema)
    {
        var definition = JsonNode.Parse(schema.RootElement.GetRawText());
        if (definition is not JsonObject root) return definition;

        root.Remove("typstRenders");
        if (root["fields"] is JsonArray fields)
            foreach (var field in fields.OfType<JsonObject>())
                field.Remove("title");

        return root;
    }
}
