using System.Text.Json;
using BHS.CRG.Application.DataSets;
using BHS.CRG.Domain.DataSets;

namespace BHS.CRG.Infrastructure.DataSets;

internal sealed record DataSetSourceTypeSettings(
    string SheetOrPath, bool SystemFile, Guid? TypeId = null, string? Mapping = null,
    string? Discriminator = null, string? ByIdColumn = null)
{
    internal readonly record struct Target(Guid TypeId, string Location);

    public static DataSetSourceTypeSettings Of(DataSetSource source, bool systemFile) =>
        new(source.SheetOrPath, systemFile, source.MaterializeTypeId, source.MaterializeMapping,
            source.MaterializeDiscriminator, source.MaterializeByIdColumn);

    public IEnumerable<Target> Targets()
    {
        if (SystemFile && SystemDataSets.TryParseObjectsMarker(SheetOrPath, out var objectsType))
            yield return new Target(objectsType, nameof(DataSetSource.SheetOrPath));
        if (TypeId is { } targetType)
            yield return new Target(targetType, nameof(DataSetSource.MaterializeTypeId));

        if (MaterializeDiscriminatorConfig.Parse(Discriminator)?.Rules is { } rules)
            foreach (var (variant, ids) in rules)
                foreach (var id in ids ?? [])
                    yield return new Target(id, nameof(DataSetSource.MaterializeDiscriminator) + Segment(variant));

        using var mapping = ParseMapping(Mapping);
        if (mapping?.RootElement.ValueKind == JsonValueKind.Object)
            foreach (var field in mapping.RootElement.EnumerateObject())
                if (field.Value.ValueKind == JsonValueKind.String)
                    foreach (var target in MappingTargets(
                        nameof(DataSetSource.MaterializeMapping) + Segment(field.Name), field.Value.GetString()))
                        yield return target;
    }

    private static IEnumerable<Target> MappingTargets(string path, string? token)
    {
        if (DataSetMappingValue.ParseRef(token) is { } reference)
            yield return new Target(reference.TypeId, path + "/@@ref");
        if (DataSetMappingValue.ParseInline(token) is not { } inline)
            yield break;
        if (inline.TypeId != Guid.Empty)
            yield return new Target(inline.TypeId, path + "/@@inline");
        foreach (var (field, value) in inline.Fields)
            foreach (var target in MappingTargets(path + Segment(field), value))
                yield return target;
    }

    // Ключ поля может содержать разделитель. Разные пути не дают права перенести оборванную ссылку.
    private static string Segment(string key) => "/" + key.Replace("~", "~0").Replace("/", "~1");

    private static JsonDocument? ParseMapping(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonDocument.Parse(json); }
        catch (JsonException) { return null; }
    }
}
