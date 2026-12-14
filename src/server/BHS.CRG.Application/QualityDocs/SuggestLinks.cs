using System.Globalization;
using System.Text.RegularExpressions;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.Documents;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using Mediator;

namespace BHS.CRG.Application.QualityDocs;

public record SuggestMaterial(string Key, string Name);
public record LinkSuggestion(string MaterialKey, string MaterialName, Guid QualityDocumentId, string DocDisplayName, double Score);

/// <summary>
/// Предлагает связи «материал → документ качества» для ещё не связанных материалов,
/// основываясь на истории связей (покрытие документа = ключи уже привязанных к нему материалов)
/// и сходстве наименований. Ничего не сохраняет — пользователь подтверждает.
/// </summary>
public record SuggestLinksQuery(Guid SetId, IReadOnlyList<SuggestMaterial> Materials) : IRequest<IReadOnlyList<LinkSuggestion>>;

public class SuggestLinksHandler(
    IRepository<DocumentSet> setRepo,
    IRepository<Section> sectionRepo,
    IRepository<MaterialQualityLink> linkRepo,
    IRepository<QualityDocument> docRepo,
    IRepository<DocumentType> typeRepo,
    IMediator mediator
) : IRequestHandler<SuggestLinksQuery, IReadOnlyList<LinkSuggestion>>
{
    private const double Threshold = 0.6;

    public async ValueTask<IReadOnlyList<LinkSuggestion>> Handle(SuggestLinksQuery q, CancellationToken ct)
    {
        var set = await setRepo.GetByIdAsync(q.SetId, ct);
        if (set is null) return [];
        var section = await sectionRepo.GetByIdAsync(set.SectionId, ct);
        var constructionId = section?.ConstructionId ?? Guid.Empty;
        var sectionId = set.SectionId;
        var setId = q.SetId;

        var links = await linkRepo.FindAsync(l =>
            (l.Scope == CatalogScope.Set && l.ScopeId == setId) ||
            (l.Scope == CatalogScope.Section && l.ScopeId == sectionId) ||
            (l.Scope == CatalogScope.Construction && l.ScopeId == constructionId) ||
            l.Scope == CatalogScope.System, ct);
        if (links.Count == 0) return [];

        var linkedKeys = links.Select(link => IdentityKey.Canonicalize(link.MaterialKey)).ToHashSet();
        var materials = q.Materials.Select(material => material with { Key = IdentityKey.Canonicalize(material.Key) })
            .Where(material => !IdentityKey.IsEmpty(material.Key) && !linkedKeys.Contains(material.Key)).ToArray();
        if (materials.Length == 0) return [];
        var types = await typeRepo.GetAllAsync(ct);
        var unitSlots = MaterialIdentity.KeysOf(types).Select((field, index) => (field, index))
            .Where(pair => CoreDirectories.IsUnitName(pair.field)).Select(pair => pair.index).ToHashSet();
        var ids = linkedKeys.Concat(materials.Select(material => material.Key))
            .SelectMany(key => key.Split(IdentityKey.Separator))
            .Select(part => Guid.TryParse(part, out var id) ? (Guid?)id : null)
            .OfType<Guid>().Distinct().ToArray();
        var unitTypes = CoreDirectories.KnownUnitTypes(types);
        var unitIds = ids.Length == 0 || unitTypes.Count == 0 ? []
            : (await mediator.Send(new CommonDataRefsByIdsQuery(unitTypes, ids), ct)).Select(row => row.Id).ToHashSet();

        // Текстовое покрытие одного сертификата складывается из связей с одинаковыми значимыми ссылками.
        var coverage = new Dictionary<(string References, Guid DocumentId), HashSet<string>>();
        foreach (var link in links)
        {
            var (refs, tokens) = EvidenceOf(IdentityKey.Canonicalize(link.MaterialKey), unitSlots, unitIds);
            var group = (refs, link.QualityDocumentId);
            if (!coverage.TryGetValue(group, out var covered)) coverage[group] = covered = [];
            covered.UnionWith(tokens);
        }

        var byReferences = coverage.ToLookup(pair => pair.Key.References);
        var docIds = coverage.Keys.Select(pair => pair.DocumentId).Distinct().ToArray();
        var docs = await docRepo.FindAsync(d => docIds.Contains(d.Id), ct);
        var docName = docs.ToDictionary(d => d.Id, d => d.DisplayName);

        var result = new List<LinkSuggestion>();
        foreach (var m in materials)
        {
            var (refs, matTokens) = EvidenceOf(m.Key, unitSlots, unitIds);
            if (matTokens.Count == 0) continue;

            Guid bestDoc = Guid.Empty;
            double bestScore = 0;
            foreach (var (group, cov) in byReferences[refs])
            {
                var overlap = matTokens.Count(t => cov.Contains(t));
                var score = (double)overlap / matTokens.Count;
                if (score > bestScore) { bestScore = score; bestDoc = group.DocumentId; }
            }

            if (bestScore >= Threshold && docName.TryGetValue(bestDoc, out var name))
                result.Add(new LinkSuggestion(m.Key, m.Name, bestDoc, name, Math.Round(bestScore, 2)));
        }

        return result.OrderByDescending(r => r.Score).ToList();
    }

    private static readonly Regex Splitter = new(@"[^\p{L}\p{Nd}]+", RegexOptions.Compiled);

    private static (string References, HashSet<string> Tokens) EvidenceOf(
        string key, IReadOnlySet<int> unitSlots, IReadOnlySet<Guid> unitIds)
    {
        var references = new List<string>();
        var tokens = new HashSet<string>();
        var parts = key.Split(IdentityKey.Separator);
        for (var index = 0; index < parts.Length; index++)
        {
            if (Guid.TryParse(parts[index], out var id))
            {
                if (!unitIds.Contains(id)) references.Add($"{index}:{id:D}");
            }
            else if (!unitSlots.Contains(index))
                tokens.UnionWith(Splitter.Split(parts[index].ToLower(CultureInfo.InvariantCulture)).Where(token => token.Length >= 2));
        }
        return (string.Join("|", references), tokens);
    }
}
