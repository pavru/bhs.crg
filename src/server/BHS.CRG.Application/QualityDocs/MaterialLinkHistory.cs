using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Schema;

namespace BHS.CRG.Application.QualityDocs;

/// <summary>Позиции в сохранённом ключе. Пустой массив отличает известную партию от старой связи без снимка.</summary>
public sealed record MaterialLinkSnapshot(Guid? MaterialTypeId, int[]? ArticleSlots, int[]? ConfirmedArticleSlots = null)
{
    // Для плоского ключа прежнего списка недостаточно. Те же позиции могли быть ссылками.
    public bool ConfirmsArticle(int slot) =>
        (MaterialTypeId.HasValue ? ArticleSlots : ConfirmedArticleSlots)?.Contains(slot) == true;
}

/// <summary>Схемы читаются один раз на пакет. Артикул фиксируется в позиции исходного ключа.</summary>
public sealed class MaterialLinkSnapshotBuilder(IReadOnlyList<DocumentType> types)
{
    private readonly Dictionary<Guid, ArticleShape> shapes = ArticleShapes(types);

    public MaterialLinkSnapshot Capture(string key, Guid? typeId)
    {
        var parts = IdentityKey.Canonicalize(key).Split(IdentityKey.Separator);
        var uuids = parts.Index().Where(part => Guid.TryParse(part.Item, out _)).Select(part => part.Index);
        if (typeId is { } id)
            return new(id, shapes.TryGetValue(id, out var shape) ? uuids.Where(shape.Articles.Contains).ToArray() : []);

        var populated = parts.Index().Where(part => part.Item.Length > 0).Select(part => part.Index).ToArray();
        var articles = uuids.Where(IsTextualArticle).ToArray();
        var confirmed = articles.Where(slot => shapes.Values.All(shape =>
            !shape.Fields.Contains(slot) || shape.Articles.Contains(slot))).ToArray();
        return new(null, articles, confirmed);

        bool IsTextualArticle(int slot)
        {
            var textual = shapes.Values.Where(shape => shape.Text.Contains(slot)).ToArray();
            var possible = textual.Where(shape => populated.All(shape.Fields.Contains)).ToArray();
            var candidates = possible.Length > 0 ? possible : textual;
            return candidates.Length > 0 && candidates.All(shape => shape.Articles.Contains(slot));
        }
    }

    public static bool ContainsUuid(string key) =>
        key.Length >= 32 && key.Split(IdentityKey.Separator).Any(part => Guid.TryParse(part, out _));

    private static Dictionary<Guid, ArticleShape> ArticleShapes(IReadOnlyList<DocumentType> types)
    {
        var byId = types.ToDictionary(type => type.Id);
        var slots = MaterialIdentity.KeysOf(types).Index().ToDictionary(key => key.Item, key => key.Index);
        var parents = types.Where(type => type.ParentId is { } parent && byId.ContainsKey(parent))
            .ToDictionary(type => type.Id, type => type.ParentId!.Value);
        var materialTypes = MaterialKeySchema.IncludeBaseTypes(
            types.Where(type => MaterialIdentity.IsMaterial(type, types)).Select(type => type.Id), parents);

        return materialTypes.ToDictionary(id => id, id =>
        {
            var tagged = SchemaTags.TaggedFieldsInSchemaOrder(byId[id], types)
                .Where(field => field.Tag.Code == FunctionalTag.NomenclatureArticle)
                .Select(field => field.Key).ToHashSet();
            var fields = DocumentTypeSchemaReader.EffectiveFields(id, byId)
                .Where(field => slots.ContainsKey(field.Key)).ToArray();
            var text = fields.Where(field => field.Type is "string" or "text" or "primitive").ToArray();
            var articles = text.Where(field => tagged.Contains(field.Key) || tagged.Count == 0
                && CoreDirectories.IsLegacyArticleField(field.Key, field.Title));
            return new ArticleShape(fields.Select(field => slots[field.Key]).ToHashSet(),
                text.Select(field => slots[field.Key]).ToHashSet(), articles.Select(field => slots[field.Key]).ToHashSet());
        });
    }

    private sealed record ArticleShape(HashSet<int> Fields, HashSet<int> Text, HashSet<int> Articles);
}

public interface IMaterialLinkHistory
{
    Task<Dictionary<Guid, MaterialLinkSnapshot>> ReadAsync(IEnumerable<Guid> linkIds, CancellationToken ct);

    /// <summary>Снимки сохраняются вместе со связями ближайшим SaveChanges.</summary>
    Task StageAsync(IReadOnlyDictionary<Guid, MaterialLinkSnapshot?> snapshots, CancellationToken ct);
}
