using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.DataSets;

namespace BHS.CRG.Application.QualityDocs;

public interface IEffectiveDataSetBindingReader
{
    Task<IReadOnlyList<DataSetBinding>> ReadAsync(CancellationToken ct);
}

internal static class MaterialBindingDependencies
{
    internal static (string? Type, Guid? Target) ShapeOf(SchemaFieldInfo? field) =>
        (field?.Type == "text" ? "string" : field?.Type, field?.TypeId);
}
