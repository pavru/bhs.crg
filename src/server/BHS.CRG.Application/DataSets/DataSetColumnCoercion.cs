using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Catalog;

namespace BHS.CRG.Application.DataSets;

public enum DataSetColumnMode { Text, Number, DocumentReference }

/// <summary>Приведение исходного текста ячейки, общее для резолва и предпросчёта ключей.</summary>
public static class DataSetColumnCoercion
{
    public const int MaxInlineDepth = 6;

    public static DataSetColumnMode ModeOf(SchemaFieldInfo? field, IReadOnlyDictionary<Guid, PrimitiveType> primitives) =>
        field switch
        {
            { Type: "doc-ref" } => DataSetColumnMode.DocumentReference,
            { Type: "number" } => DataSetColumnMode.Number,
            { Type: "primitive", TypeId: { } id } when primitives.GetValueOrDefault(id)?.BaseType == "number"
                => DataSetColumnMode.Number,
            _ => DataSetColumnMode.Text,
        };
}
