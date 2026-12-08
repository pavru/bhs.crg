using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using BHS.CRG.Domain.Common;
using BHS.CRG.Modules.Plan.Data;
using BHS.CRG.Modules.Plan.Matching;

namespace BHS.CRG.Modules.Plan.Endpoints;

public record RowMatchChoiceRequest(
    Guid? WorkTypeId, Guid? UnitId,
    [property: JsonConverter(typeof(RowMatchDecimalConverter))] decimal? Factor,
    IReadOnlyList<RowMatchAssignmentRequest>? Assignments)
{
    internal IReadOnlyList<WorkAssignmentChoice> Choices() =>
        MatchEndpoints.Choices(Assignments?.Select(x => x?.Choice()!).ToArray(), WorkTypeId, UnitId, Factor);
}

public sealed record RowMatchAssignmentRequest(Guid WorkTypeId, Guid? UnitId, bool IsPrimary, string Mode,
    [property: JsonConverter(typeof(RowMatchDecimalConverter))] decimal? Factor,
    [property: JsonConverter(typeof(RowMatchDecimalConverter))] decimal? Volume)
{
    internal WorkAssignmentChoice Choice() => new(WorkTypeId, UnitId, IsPrimary, Mode, Factor, Volume);
}

internal sealed partial class RowMatchDecimalConverter : JsonConverter<decimal?>
{
    public override decimal? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null) return null;
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetDecimal(out var legacy)) return legacy;
        if (reader.TokenType == JsonTokenType.String && reader.GetString() is { } text
            && ExactDecimal().IsMatch(text) && decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var value)) return value;
        throw new JsonException("Введите десятичное значение: до двенадцати целых и шести дробных знаков.");
    }

    public override void Write(Utf8JsonWriter writer, decimal? value, JsonSerializerOptions options)
    {
        if (value is { } number) writer.WriteNumberValue(number);
        else writer.WriteNullValue();
    }

    [GeneratedRegex(@"\A-?[0-9]{1,12}(?:\.[0-9]{1,6})?\z")]
    private static partial Regex ExactDecimal();
}

internal sealed record AssignmentPreview(Guid WorkTypeId, string WorkTypeName, Guid UnitId, string Unit,
    bool IsPrimary, string Mode, string? Factor, string? Volume, string? Reason);

internal sealed record RowMatchPreview(string Version, string PreviewFingerprint, IReadOnlyList<AssignmentPreview> Assignments)
{
    internal static string? Exact(decimal? value) => value?.ToString("0.############################", CultureInfo.InvariantCulture);

    internal static RowMatchPreview Of(string version, EstimateRow row, IReadOnlyList<WorkAssignmentChoice> choices,
        IReadOnlyList<ResolvedWorkAssignment> resolved)
    {
        var items = resolved.Select(item =>
        {
            var volume = item.Quantity(row.SourceVolume);
            return new AssignmentPreview(item.WorkType.Id, item.WorkType.DisplayName, item.Unit.Id, item.Unit.Name,
                item.IsPrimary, item.Mode == AssignmentVolumeMode.Factor ? "factor" : "explicit",
                Exact(item.Factor), Exact(volume), volume is null ? "В смете не указан исходный объём." : null);
        }).ToArray();
        var input = choices.Select(x => new { x.WorkTypeId, x.UnitId, x.IsPrimary, x.Mode,
            Factor = Exact(x.Factor), Volume = Exact(x.Volume) });
        var snapshot = JsonSerializer.SerializeToUtf8Bytes(new { version, row.Id, row.SourceUnit,
            SourceVolume = Exact(row.SourceVolume), Input = input, Assignments = items });
        return new(version, Convert.ToHexString(SHA256.HashData(snapshot)), items);
    }
}

internal sealed class AssignmentInputException(Guid workTypeId, string message, bool catalogChanged = false,
    Exception? inner = null) : InvalidRequestException(message, inner)
{
    internal Guid WorkTypeId { get; } = workTypeId;
    internal bool CatalogChanged { get; } = catalogChanged;
}
