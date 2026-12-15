using BHS.CRG.Application.Documents;
using BHS.CRG.Domain.Documents;

namespace BHS.CRG.Application.QualityDocs;

/// <summary>Позиции в сохранённом ключе. Пустой массив отличает известную партию от старой связи без снимка.</summary>
public sealed record MaterialLinkSnapshot(Guid? MaterialTypeId, int[]? ArticleSlots);

/// <summary>Схемы читаются один раз на пакет. Артикул фиксируется в позиции исходного ключа.</summary>
public sealed class MaterialLinkSnapshotBuilder(IReadOnlyList<DocumentType> types)
{
    private readonly HistoryArticleSlots articles =
        MaterialIdentity.HistorySlotsOf(types, CoreDirectories.KnownUnitTypes(types)).Articles;

    public MaterialLinkSnapshot Capture(string key, Guid? typeId)
    {
        var parts = IdentityKey.Canonicalize(key).Split(IdentityKey.Separator);
        var uuids = parts.Index().Where(part => Guid.TryParse(part.Item, out _)).Select(part => part.Index);
        return new(typeId, articles.For(typeId, parts, uuids).Order().ToArray());
    }

    public static bool ContainsUuid(string key) =>
        key.Length >= 32 && key.Split(IdentityKey.Separator).Any(part => Guid.TryParse(part, out _));
}

public interface IMaterialLinkHistory
{
    Task<Dictionary<Guid, MaterialLinkSnapshot>> ReadAsync(IEnumerable<Guid> linkIds, CancellationToken ct);

    /// <summary>Снимки сохраняются вместе со связями ближайшим SaveChanges.</summary>
    Task StageAsync(IReadOnlyDictionary<Guid, MaterialLinkSnapshot?> snapshots, CancellationToken ct);
}
