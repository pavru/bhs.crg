using System.Text.Json;
using BHS.CRG.Application.Common;

namespace BHS.CRG.Application.Documents;

/// <summary>Проверяет структуру вариантов печати перед записью схемы.</summary>
public static class TypstRenderSchema
{
    public static void EnsureValid(JsonElement schema, string typeName)
    {
        if (schema.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("typstRenders", out var renders)
            || renders.ValueKind == JsonValueKind.Null)
            return;

        if (renders.ValueKind != JsonValueKind.Array)
            throw new ConflictException($"Варианты печати Typst типа «{typeName}» должны быть массивом.");

        var index = 0;
        foreach (var render in renders.EnumerateArray())
        {
            index++;
            if (render.ValueKind != JsonValueKind.Object
                || !IsString(render, "fnName") || !IsString(render, "block")
                || (render.TryGetProperty("name", out var name) && name.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)))
                throw new ConflictException($"Вариант печати Typst №{index} типа «{typeName}»: имя функции и блок должны быть строками, подпись варианта — строкой или пустой.");
        }
    }

    private static bool IsString(JsonElement render, string property) =>
        render.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String;
}
