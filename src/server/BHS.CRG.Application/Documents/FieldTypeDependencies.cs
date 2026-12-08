using System.Text.Json;
using BHS.CRG.Application.Common;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;

namespace BHS.CRG.Application.Documents;

internal static class FieldTypeDependencies
{
    internal static async Task ValidateNewAsync(
        string owner, JsonDocument schema, JsonDocument? previous, IRepository<PrimitiveType> primitives,
        IRepository<EnumType> enumerations, CancellationToken ct)
    {
        var existing = previous is null ? [] : Read(previous.RootElement).ToList();
        foreach (var reference in Read(schema.RootElement))
        {
            if (existing.Remove(reference)) continue;
            IFieldType? target = reference.Kind == "enum"
                ? await enumerations.GetByIdAsync(reference.Id, ct)
                : await primitives.GetByIdAsync(reference.Id, ct);
            RequireAllowed(owner, reference.Key, target);
        }
    }

    internal static IFieldType RequireAllowed(string owner, string key, IFieldType? target)
    {
        if (target is null)
            throw new ConflictException($"У поля «{key}» отсутствует определение типа поля.");
        if (!TypeOwnershipRules.Allows(owner, target.Module))
            throw new ConflictException($"Поле «{key}» ссылается на тип «{target.Name}» владельца «{target.Module}». "
                + "Опора разрешена на ядро и на своего владельца.");
        return target;
    }

    private static IEnumerable<FieldReference> Read(JsonElement node)
    {
        if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in node.EnumerateArray())
                foreach (var reference in Read(item))
                    yield return reference;
            yield break;
        }
        if (node.ValueKind != JsonValueKind.Object) yield break;

        if (node.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
            && type.GetString() is "enum" or "primitive"
            && node.TryGetProperty("typeId", out var id) && id.ValueKind == JsonValueKind.String
            && Guid.TryParse(id.GetString(), out var parsed))
        {
            var key = node.TryGetProperty("key", out var field) && field.ValueKind == JsonValueKind.String
                ? field.GetString() : null;
            yield return new FieldReference(type.GetString()!, parsed, key ?? "");
        }

        foreach (var property in node.EnumerateObject())
            foreach (var reference in Read(property.Value))
                yield return reference;
    }

    private sealed record FieldReference(string Kind, Guid Id, string Key);
}
