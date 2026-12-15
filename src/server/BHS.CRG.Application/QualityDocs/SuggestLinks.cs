using System.Globalization;
using System.Text.RegularExpressions;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Generation;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using Mediator;

namespace BHS.CRG.Application.QualityDocs;

public record SuggestMaterial(string Key, string Name)
{
    public Guid? MaterialTypeId { get; init; }
}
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
    IMaterialLinkHistory linkHistory,
    IRepository<QualityDocument> docRepo,
    IRepository<DocumentType> typeRepo,
    IEntityResolver entities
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
        var unitTypes = CoreDirectories.KnownUnitTypes(types);
        var (unitSlots, textSlots, mixedSlots, articles, catalogTypes) = MaterialIdentity.HistorySlotsOf(types, unitTypes);
        var positions = linkedKeys.Concat(materials.Select(material => material.Key))
            .SelectMany(key => key.Split(IdentityKey.Separator)
                .Select((part, slot) => (Slot: slot, Id: Guid.TryParse(part, out var id) ? (Guid?)id : null)))
            .Where(position => position.Id.HasValue && !textSlots.Contains(position.Slot))
            .Select(position => (position.Slot, Id: position.Id!.Value)).Distinct().ToArray();
        var ids = positions.Select(position => position.Id).Where(id => id != Guid.Empty).Distinct().ToArray();
        var typesById = types.ToDictionary(type => type.Id);
        var records = ids.Length == 0 ? null
            : await entities.ReadQualityReferencesAsync(setId, ids, typesById, ct);
        // В смешанной позиции UUID остаётся ссылкой, когда найдена видимая запись
        // подходящего типа; иначе UUID может быть строковым значением.
        var textUuids = positions.Where(position => mixedSlots.Contains(position.Slot) &&
            (records?.GetValueOrDefault(position.Id) is not { } entry ||
             catalogTypes.TryGetValue(position.Slot, out var targets) && !targets.Any(target =>
                 DocumentTypeSchemaReader.IsSameOrDescendant(entry.TypeId, target, typesById)))).ToHashSet();
        var unitIds = records?.Where(pair => unitTypes.Contains(pair.Value.TypeId)).Select(pair => pair.Key).ToHashSet() ?? [];
        var nameCandidates = records is null ? [] : positions
            .Where(position => !textUuids.Contains(position) && !unitIds.Contains(position.Id) && records.ContainsKey(position.Id))
            .ToDictionary(position => position, position => records[position.Id]);
        IReadOnlyDictionary<(int Slot, Guid Id), string>? names = null;

        // Слова из истории объединяются только при одинаковых ссылках и строковых UUID.
        var snapshots = await linkHistory.ReadAsync(links.Select(link => link.Id), ct);
        var history = links.Select(link =>
        {
            var snapshot = snapshots.GetValueOrDefault(link.Id);
            var saved = snapshot?.ArticleSlots?.ToHashSet();
            // У плоской связи без типа UUID в смешанной позиции может быть ссылкой на карточку.
            var typedArticles = snapshot?.MaterialTypeId is { } typeId ? saved ?? articles.ForType(typeId) : articles.ForType(null);
            var evidence = EvidenceOf(IdentityKey.Canonicalize(link.MaterialKey), unitSlots, textSlots,
                textUuids, unitIds, typedArticles);
            return new HistoryRow(link.QualityDocumentId, evidence,
                saved ?? articles.For(snapshot?.MaterialTypeId, evidence.Parts, evidence.Uuids.Keys));
        }).ToArray();
        var exactCoverage = history.GroupBy(row => (row.Evidence.Signature, row.DocumentId,
                Articles: string.Join(",", row.ArticleSlots.Order())))
            .Select(group => (group.Key.Signature, group.Key.DocumentId, ArticleSlots: group.First().ArticleSlots,
                Tokens: group.SelectMany(row => row.Evidence.Tokens).ToHashSet()))
            .ToLookup(group => group.Signature);
        var probes = materials.Select(material => (Material: material, Evidence: ReadEvidence(material.Key, material.MaterialTypeId)))
            .ToArray();
        var byToken = nameCandidates.Count > 0 || history.Any(row => row.Evidence.Uuids.Count > 0)
            || probes.Any(row => row.Evidence.Uuids.Count > 0)
            ? history.SelectMany(row => row.Evidence.CandidateTokens.Select(token => (token, row)))
                .ToLookup(pair => pair.token, pair => pair.row)
            : null;
        var docIds = history.Select(row => row.DocumentId).Distinct().ToArray();
        var docs = await docRepo.FindAsync(d => docIds.Contains(d.Id), ct);
        var docName = docs.ToDictionary(d => d.Id, d => d.DisplayName);

        var result = new List<LinkSuggestion>();
        foreach (var (m, material) in probes)
        {
            var articleSlots = articles.For(m.MaterialTypeId, material.Parts, material.Uuids.Keys);
            var articleCount = material.Uuids.Keys.Count(articleSlots.Contains);
            if (material.Tokens.Count == 0 && articleCount == 0) continue;

            Guid bestDoc = Guid.Empty;
            double bestScore = 0;
            var bestMatchedArticles = 0;
            foreach (var group in exactCoverage[material.Signature])
                Score(group.DocumentId, material.Tokens, group.Tokens,
                    material.Uuids.Keys.Count(slot => articleSlots.Contains(slot) && group.ArticleSlots.Contains(slot)));
            if (byToken is not null && (bestScore < 1 || bestMatchedArticles < articleCount))
            {
                var candidates = material.CandidateTokens.SelectMany(token => byToken[token]).Distinct()
                    .Where(row => row.Evidence.Signature != material.Signature).ToArray();
                if (names is null && nameCandidates.Count > 0 && candidates.Any(row =>
                    row.Evidence.References.Count != material.References.Count
                    || row.Evidence.References.Keys.Any(index => !material.References.ContainsKey(index))))
                    names = await entities.ReadUniqueQualityReferenceNamesAsync(setId, nameCandidates, catalogTypes, types, ct);
                foreach (var match in CompatibleCoverage(material, candidates, names, articleSlots))
                    Score(match.DocumentId, match.MaterialTokens, match.Covered, match.MatchedArticles);
            }

            if (bestScore >= Threshold && docName.TryGetValue(bestDoc, out var name))
                result.Add(new LinkSuggestion(m.Key, m.Name, bestDoc, name, Math.Round(bestScore, 2)));

            void Score(Guid doc, HashSet<string> materialTokens, HashSet<string> covered, int matchedArticles)
            {
                var compared = materialTokens.Count + matchedArticles;
                if (compared == 0) return;
                var similarity = (double)(materialTokens.Count(covered.Contains) + matchedArticles) / compared;
                var score = matchedArticles > 0 ? Threshold + (1 - Threshold) * similarity : similarity;
                if (score < Threshold || matchedArticles < bestMatchedArticles
                    || matchedArticles == bestMatchedArticles && score <= bestScore) return;
                bestScore = score;
                bestDoc = doc;
                bestMatchedArticles = matchedArticles;
            }
        }

        return result.OrderByDescending(r => r.Score).ToList();

        KeyEvidence ReadEvidence(string key, Guid? typeId) =>
            EvidenceOf(key, unitSlots, textSlots, textUuids, unitIds, articles.ForType(typeId));
    }

    private static readonly Regex Splitter = new(@"[^\p{L}\p{Nd}]+", RegexOptions.Compiled);

    private sealed record HistoryRow(Guid DocumentId, KeyEvidence Evidence, IReadOnlySet<int> ArticleSlots);

    private sealed record KeyEvidence(string[] Parts, Dictionary<int, Guid> References,
        Dictionary<int, string[]> Text, Dictionary<int, string> Uuids)
    {
        public (string References, string Uuids) Signature { get; } =
            (ReferenceSignature(References), UuidSignature(Uuids));
        public HashSet<string> Tokens { get; } = Text.Values.SelectMany(tokens => tokens).ToHashSet();
        public IEnumerable<string> CandidateTokens => Tokens.Concat(Uuids.Values);

        public HashSet<string> TokensOutside(IReadOnlyDictionary<int, Guid> qualifiers) => Text
            .Where(pair => !qualifiers.ContainsKey(pair.Key)).SelectMany(pair => pair.Value).ToHashSet();
    }

    private static KeyEvidence EvidenceOf(string key, IReadOnlySet<int> unitSlots, IReadOnlySet<int> textSlots,
        IReadOnlySet<(int Slot, Guid Id)> textUuids, IReadOnlySet<Guid> unitIds, IReadOnlySet<int> typedArticles)
    {
        var references = new Dictionary<int, Guid>();
        var text = new Dictionary<int, string[]>();
        var uuids = new Dictionary<int, string>();
        var parts = key.Split(IdentityKey.Separator);
        for (var index = 0; index < parts.Length; index++)
        {
            if (Guid.TryParse(parts[index], out var id))
            {
                if (typedArticles.Contains(index) || textSlots.Contains(index) || textUuids.Contains((index, id)))
                {
                    if (!unitSlots.Contains(index))
                        uuids.Add(index, parts[index]);
                }
                else if (!unitIds.Contains(id)) references.Add(index, id);
            }
            else if (!unitSlots.Contains(index))
                text.Add(index, Splitter.Split(parts[index].ToLower(CultureInfo.InvariantCulture))
                    .Where(token => token.Length >= 2).ToArray());
        }
        return new(parts, references, text, uuids);
    }

    private static IEnumerable<(Guid DocumentId, HashSet<string> MaterialTokens, HashSet<string> Covered, int MatchedArticles)>
        CompatibleCoverage(KeyEvidence material, IEnumerable<HistoryRow> candidates,
            IReadOnlyDictionary<(int Slot, Guid Id), string>? names, IReadOnlySet<int> articleSlots)
    {
        var coverage = new Dictionary<(Guid DocumentId, string References, string Uuids, int MatchedArticles),
            (HashSet<string> Material, HashSet<string> Covered)>();
        foreach (var (documentId, previous, previousArticleSlots) in candidates)
        {
            var qualifiers = new Dictionary<int, Guid>(material.References);
            if (!AddMatchingReferences(material, previous, qualifiers, names)
                || !AddMatchingReferences(previous, material, qualifiers, names)) continue;
            if (!AllowUuidSlots(material, previous, qualifiers) || !AllowUuidSlots(previous, material, qualifiers)) continue;
            var matchedArticles = material.Uuids.Keys.Count(index => articleSlots.Contains(index)
                && !qualifiers.ContainsKey(index) && previous.Uuids.ContainsKey(index)
                && previousArticleSlots.Contains(index));
            // Пустой компонент допускает отдельное предложение по истории, но не склеивает
            // покрытие строк с разными UUID в один набор слов.
            var uuids = UuidSignature(previous.Uuids.Where(pair => !qualifiers.ContainsKey(pair.Key)));
            var group = (documentId, ReferenceSignature(qualifiers), uuids, matchedArticles);
            if (!coverage.TryGetValue(group, out var entry))
                coverage[group] = entry = (material.TokensOutside(qualifiers), []);
            entry.Covered.UnionWith(previous.TokensOutside(qualifiers));
        }
        return coverage.Select(pair => (pair.Key.DocumentId, pair.Value.Material, pair.Value.Covered, pair.Key.MatchedArticles));
    }

    private static bool AllowUuidSlots(KeyEvidence owner, KeyEvidence other, IReadOnlyDictionary<int, Guid> qualifiers)
    {
        foreach (var (index, uuid) in owner.Uuids)
        {
            if (qualifiers.ContainsKey(index)) continue;
            var otherValue = other.Parts.ElementAtOrDefault(index);
            if (string.IsNullOrEmpty(otherValue)) continue;
            if (uuid != other.Uuids.GetValueOrDefault(index)) return false;
        }
        return true;
    }

    private static bool AddMatchingReferences(KeyEvidence owner, KeyEvidence other, Dictionary<int, Guid> qualifiers,
        IReadOnlyDictionary<(int Slot, Guid Id), string>? names)
    {
        foreach (var (index, id) in owner.References)
        {
            if (other.References.TryGetValue(index, out var otherId))
            {
                if (id != otherId) return false;
            }
            else if (names is null || !names.TryGetValue((index, id), out var name)
                || name.Length == 0 || other.Parts.ElementAtOrDefault(index) != name)
                return false;
            qualifiers[index] = id;
        }
        return true;
    }

    private static string ReferenceSignature(IReadOnlyDictionary<int, Guid> references) =>
        string.Join("|", references.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key}:{pair.Value:D}"));

    private static string UuidSignature(IEnumerable<KeyValuePair<int, string>> uuids) =>
        string.Join("|", uuids.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key}:{pair.Value}"));
}
