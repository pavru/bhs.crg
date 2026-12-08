using BHS.CRG.Application.Catalog;
using BHS.CRG.Domain.Catalog;

namespace BHS.CRG.Infrastructure.Persistence;

/// <summary>Предметный доступ к вариантам классификации через общее объявление.</summary>
public static class ClassificationTreeEnum
{
    public static Task ProjectAsync(AppDbContext db, CancellationToken ct) =>
        FieldTypeProjector.ProjectAsync(db, [FieldTypeDeclarations.ClassificationTree], ct);

    public static ClassificationTrees.Option[] ReadValidatedOptions(EnumType definition) =>
        FieldTypePolicy.Validate(definition, FieldTypeDeclarations.ClassificationTree)
            .Select(value => new ClassificationTrees.Option(value.Code, value.Label)).ToArray();
}
