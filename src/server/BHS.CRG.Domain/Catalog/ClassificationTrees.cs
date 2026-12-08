using System.Text.Json;
using BHS.CRG.Domain.Objects;

namespace BHS.CRG.Domain.Catalog;

/// <summary>Каноническая идентичность классификации и реквизиты её узлов.</summary>
public static class ClassificationTrees
{
    public const string GroupTypeCode = "ГруппаКлассификации";
    public const string TreeKey = "Дерево";
    public const string ParentKey = "Родитель";
    public const string EnumCode = "classification-tree";
    public const string EnumName = "Дерево групп";
    public const string Nomenclature = "nomenclature";
    public const string WorkType = "work-type";
    private const int GroupNameLimit = 200;
    public static string InvalidGroupName => $"Название группы должно содержать от 1 до {GroupNameLimit} символов.";

    public static readonly Guid EnumId = Guid.Parse("86e53bd7-d606-41f0-bf95-c7cd41d80b0e");
    public static readonly Guid GroupTypeId = Guid.Parse("ef7f892e-efb8-4cf5-9a9e-c54fa420a2f9");

    public sealed record Option(string Code, string Label);

    public static IReadOnlyList<Option> SystemOptions { get; } =
        Array.AsReadOnly(new[] { new Option(Nomenclature, "Номенклатура"), new(WorkType, "Вид работ") });

    public static bool IsSystem(string code) => code is Nomenclature or WorkType;

    public static bool IsReservedEnumCode(string code) =>
        string.Equals(code.Trim(), EnumCode, StringComparison.OrdinalIgnoreCase);

    public static bool IsReservedEnum(EnumType type) => type.Id == EnumId || IsReservedEnumCode(type.Code);

    public static bool IsGroupCode(string code) =>
        string.Equals(code.Trim(), GroupTypeCode, StringComparison.OrdinalIgnoreCase);

    public static string? NormalizedGroupName(string? name)
    {
        var trimmed = name?.Trim();
        return trimmed is { Length: > 0 and <= GroupNameLimit } ? trimmed : null;
    }

    public static JsonDocument OptionsJson(IEnumerable<Option> options) =>
        JsonSerializer.SerializeToDocument(options.Select(o => new { code = o.Code, label = o.Label }));

    public static Option[] ReadOptions(JsonDocument values) => values.RootElement.EnumerateArray()
        .Select(value => new Option(value.GetProperty("code").GetString() ?? "", value.GetProperty("label").GetString() ?? ""))
        .ToArray();

    public static JsonDocument GroupData(string tree, Guid? parentId)
    {
        var fields = new Dictionary<string, object> { [TreeKey] = tree };
        if (parentId is { } id)
            fields.Add(ParentKey, new Dictionary<string, object> { ["$ref"] = "catalog", ["entryId"] = id });
        return JsonSerializer.SerializeToDocument(fields);
    }

    public static string? GroupTree(DomainObject group) => group.Data.RootElement is { ValueKind: JsonValueKind.Object } data
        && data.TryGetProperty(TreeKey, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    public static Guid? ParentId(DomainObject group) => group.Data.RootElement is { ValueKind: JsonValueKind.Object } data
        && data.TryGetProperty(ParentKey, out var parent) && parent.ValueKind == JsonValueKind.Object
        && parent.TryGetProperty("$ref", out var kind) && kind.ValueKind == JsonValueKind.String && kind.GetString() == "catalog"
        && parent.TryGetProperty("entryId", out var value) && value.ValueKind == JsonValueKind.String
        && Guid.TryParse(value.GetString(), out var id) ? id : null;
}
