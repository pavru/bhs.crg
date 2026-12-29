using System.Text.Json;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Common;
using BHS.CRG.Domain.Documents;

namespace BHS.CRG.Application.Documents;

public interface IUnitCatalogWritePermission
{
    Task<bool> IsGrantedAsync(CancellationToken ct);
}

/// <summary>Предметная правка относится к типу самой записи, включая прежний корень единиц.</summary>
public sealed class UnitCatalogWrites(IUnitCatalogWritePermission permission, IDocumentTypeRepository types)
{
    private const string KeyChangeRefusal = "Для переноса ключей системных единиц измерения требуется предметное право.";

    public static IReadOnlyDictionary<Guid, DocumentType>? Family(IReadOnlyList<DocumentType> definitions) =>
        CoreDirectories.ReferenceFamily(definitions, CoreRecordTypes.UnitCode);

    public Task EnsureAllowedAsync(IEnumerable<Guid> typeIds, CancellationToken ct,
        IReadOnlyList<DocumentType>? definitions = null) =>
        EnsureAllowedAsync(typeIds, ct, definitions, forObjectWrite: false);

    public Task EnsureStableAllowedAsync(IEnumerable<Guid> typeIds, CancellationToken ct) =>
        EnsureAllowedAsync(typeIds, ct, definitions: null, forObjectWrite: true);

    private async Task EnsureAllowedAsync(IEnumerable<Guid> typeIds, CancellationToken ct,
        IReadOnlyList<DocumentType>? definitions, bool forObjectWrite)
    {
        // Обычные ворота маршрута остаются обязательными. Эта проверка ограничивает только семейство.
        if (await permission.IsGrantedAsync(ct)) return;
        var targets = typeIds.ToHashSet();
        if (targets.Count == 0) return;
        definitions ??= forObjectWrite
            ? await types.ReadStableDefinitionsForObjectWriteAsync(ct)
            : await types.GetAllAsync(ct);
        var family = Family(definitions);
        if (family is not null && targets.Overlaps(family.Keys))
            throw new ForbiddenException("Для изменения системных единиц измерения требуется предметное право.");
    }

    internal async Task EnsureSchemaKeyChangeAllowedAsync(DocumentType type, JsonDocument schema,
        IReadOnlyList<FieldKeyRename?>? renames, IReadOnlyList<DocumentType> definitions, CancellationToken ct)
    {
        if (await permission.IsGrantedAsync(ct) || Family(definitions) is not { Count: > 0 } family) return;
        var before = definitions.ToDictionary(item => item.Id);
        var affected = family.Keys.Where(id => DocumentTypeSchemaReader.IsSameOrDescendant(id, type.Id, before)).ToArray();
        if (affected.Length == 0) return;
        if (renames?.Any(rename => rename is not null && rename.OldKey != rename.NewKey) == true)
            throw new ForbiddenException(KeyChangeRefusal);

        var after = new Dictionary<Guid, DocumentType>(before) { [type.Id] = type.WithSchema(schema) };
        foreach (var id in affected)
        {
            var nextKeys = DocumentTypeSchemaReader.EffectiveFields(id, after)
                .Select(field => field.Key).ToHashSet(StringComparer.Ordinal);
            if (DocumentTypeSchemaReader.EffectiveFields(id, before).Any(field => !nextKeys.Contains(field.Key)))
                throw new ForbiddenException(KeyChangeRefusal);
        }
    }
}
