using System.Text.Json;
using System.Text.Json.Serialization;
using BHS.CRG.Domain.Common;
using BHS.CRG.Domain.Documents;

namespace BHS.CRG.Domain.Catalog;

/// <summary>
/// Переиспользуемый список вариантов для полей типа "enum" (issue #59) — используется в схемах
/// DocumentType через type="enum" + typeId (вместо инлайн options: string[] в самом поле).
/// Значения — пары код+имя: код хранится в реквизитах, имя резолвится при отображении/генерации,
/// чтобы переименование варианта в реестре не портило уже сохранённые документы.
/// </summary>
public class EnumType : Entity, IFieldType
{
    public string Module { get; private set; } = TypeOwner.Core;
    public SchemaEditLevel EditLevel { get; private set; }
    public bool IsSystemManaged { get; private set; }
    public bool DefinitionEditable => !IsSystemManaged && EditLevel == SchemaEditLevel.Open;
    public bool SupportsValueExtensions => IsSystemManaged && EditLevel is SchemaEditLevel.Open or SchemaEditLevel.Extendable;
    public string[] ProtectedValueCodes { get; private set; } = [];

    public string Name { get; private set; } = default!;

    /// <summary>Уникальный код: status, unit, …</summary>
    public string Code { get; private set; } = default!;

    public string? Description { get; private set; }

    /// <summary>JSON-массив [{code, label}] — варианты перечисления.</summary>
    public JsonDocument Values { get; private set; } = default!;

    /// <summary>Произвольная группа для отображения на странице типов (null — без группы).</summary>
    public string? Group { get; private set; }

    [JsonIgnore]
    public uint RowVersion { get; private set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Version => IsSystemManaged
        ? RowVersion.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;

    public void ConfirmDeclaration(string module, SchemaEditLevel level, string[] protectedValueCodes)
    {
        Module = module;
        EditLevel = level;
        IsSystemManaged = true;
        ProtectedValueCodes = protectedValueCodes;
    }

    private EnumType() { }

    public static EnumType Create(string name, string code, string? description, JsonDocument values)
        => new() { Name = name, Code = code, Description = description, Values = values };

    public void Update(string name, string code, string? description, JsonDocument values)
    {
        Name = name; Code = code; Description = description; Values = values;
        TouchUpdatedAt();
    }

    public void SetGroup(string? group) { Group = string.IsNullOrWhiteSpace(group) ? null : group.Trim(); TouchUpdatedAt(); }

    public static EnumType Restore(
        Guid id, string name, string code, string? description, JsonDocument values,
        DateTimeOffset createdAt, DateTimeOffset updatedAt, string? group = null)
        => new()
        {
            Id = id, Name = name, Code = code, Description = description, Values = values,
            CreatedAt = createdAt, UpdatedAt = updatedAt, Group = group,
        };
}
