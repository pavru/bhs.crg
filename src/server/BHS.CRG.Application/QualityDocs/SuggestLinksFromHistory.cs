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

/// <summary>Подбор по истории с учётом ссылочных компонентов ключа.</summary>
public record SuggestLinksFromHistoryQuery(Guid SetId, IReadOnlyList<SuggestMaterial> Materials)
    : IRequest<IReadOnlyList<LinkSuggestion>>;

public sealed class SuggestLinksFromHistoryHandler(
    IRepository<DocumentSet> setRepo,
    IRepository<Section> sectionRepo,
    IRepository<MaterialQualityLink> linkRepo,
    IRepository<QualityDocument> docRepo,
    IRepository<DocumentType> typeRepo,
    IEntityResolver entities
) : IRequestHandler<SuggestLinksFromHistoryQuery, IReadOnlyList<LinkSuggestion>>
{
    private const double Threshold = 0.6;
    private static readonly Regex Splitter = new(@"[^\p{L}\p{Nd}]+", RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    public async ValueTask<IReadOnlyList<LinkSuggestion>> Handle(SuggestLinksFromHistoryQuery q, CancellationToken ct)
    {
        var set = await setRepo.GetByIdAsync(q.SetId, ct);
        if (set is null) return [];
        var section = await sectionRepo.GetByIdAsync(set.SectionId, ct);
        var constructionId = section?.ConstructionId ?? Guid.Empty;
        var links = await linkRepo.FindAsync(link =>
            link.Scope == CatalogScope.Set && link.ScopeId == q.SetId ||
            link.Scope == CatalogScope.Section && link.ScopeId == set.SectionId ||
            link.Scope == CatalogScope.Construction && link.ScopeId == constructionId ||
            link.Scope == CatalogScope.System, ct);
        if (links.Count == 0) return [];

        // Перекрытая связь не даёт покрытие истории для этого комплекта.
        var effectiveLinks = links.OrderBy(link => link.Scope).ThenBy(link => link.Id)
            .Select(link => (Key: IdentityKey.Canonicalize(link.MaterialKey), link.QualityDocumentId))
            .DistinctBy(link => link.Key).ToArray();
        var linkedKeys = effectiveLinks.Select(link => link.Key).ToHashSet();
        var materials = q.Materials.Select(material => material with { Key = IdentityKey.Canonicalize(material.Key) })
            .Where(material => !IdentityKey.IsEmpty(material.Key) && !linkedKeys.Contains(material.Key)).ToArray();
        if (materials.Length == 0) return [];

        var types = await typeRepo.GetAllAsync(ct);
        var typesById = types.ToDictionary(type => type.Id);
        var unitTypes = CoreDirectories.KnownUnitTypes(types);
        var (textUnitSlots, textSlots, mixedSlots, catalogTypes) = MaterialIdentity.HistorySlotsOf(types, unitTypes);
        var positions = linkedKeys.Concat(materials.Select(material => material.Key))
            .SelectMany(key => key.Split(IdentityKey.Separator)
                .Select((part, slot) => (Slot: slot, Id: Guid.TryParse(part, out var id) ? (Guid?)id : null)))
            .Where(position => position.Id.HasValue && !textSlots.Contains(position.Slot))
            .Select(position => (position.Slot, Id: position.Id!.Value)).Distinct().ToArray();
        var ids = positions.Select(position => position.Id).Where(id => id != Guid.Empty).Distinct().ToArray();
        var records = ids.Length == 0 ? null : await entities.ReadQualityReferencesAsync(q.SetId, ids, typesById, ct);
        // В смешанной позиции UUID может оказаться текстом, если подходящей видимой карточки нет.
        var textUuids = positions.Where(position => mixedSlots.Contains(position.Slot) &&
            (records?.GetValueOrDefault(position.Id) is not { } entry ||
             catalogTypes.TryGetValue(position.Slot, out var targets) && !targets.Any(target =>
                 DocumentTypeSchemaReader.IsSameOrDescendant(entry.TypeId, target, typesById)))).ToHashSet();
        var unitIds = records?.Where(pair => unitTypes.Contains(pair.Value.TypeId)).Select(pair => pair.Key).ToHashSet() ?? [];
        var nameCandidates = records is null ? [] : positions
            .Where(position => !textUuids.Contains(position) && !unitIds.Contains(position.Id) && records.ContainsKey(position.Id))
            .ToDictionary(position => position, position => records[position.Id]);

        var history = effectiveLinks.Select(link => new HistoryRow(link.QualityDocumentId, ReadEvidence(link.Key))).ToArray();
        var exactCoverage = history.GroupBy(row => (row.Evidence.Signature, row.DocumentId))
            .Select(group => (group.Key.Signature, group.Key.DocumentId,
                Tokens: group.SelectMany(row => row.Evidence.Tokens).ToHashSet()))
            .ToLookup(group => group.Signature);
        ILookup<string, HistoryRow>? byToken = null;
        var docIds = history.Select(row => row.DocumentId).Distinct().ToArray();
        var docs = await docRepo.FindAsync(doc => docIds.Contains(doc.Id), ct);
        var docNames = docs.ToDictionary(doc => doc.Id, doc => doc.DisplayName);

        IReadOnlyDictionary<(int Slot, Guid Id), IReadOnlySet<string>>? names = null;
        var result = new List<LinkSuggestion>();
        foreach (var material in materials)
        {
            var evidence = ReadEvidence(material.Key);
            if (evidence.Tokens.Count == 0) continue;
            Guid bestDoc = Guid.Empty;
            double bestScore = 0;
            foreach (var match in exactCoverage[evidence.Signature])
                Score(match.DocumentId, evidence.Tokens, match.Tokens);
            if (bestScore < 1 && (exactCoverage.Count > 1 || !exactCoverage.Contains(evidence.Signature)))
            {
                byToken ??= history.SelectMany(row => row.Evidence.Tokens.Select(token => (token, row)))
                    .ToLookup(pair => pair.token, pair => pair.row);
                var candidates = evidence.Tokens.SelectMany(token => byToken[token])
                    .Where(row => row.Evidence.Signature != evidence.Signature).Distinct().ToArray();
                if (names is null && nameCandidates.Count > 0 && candidates.Any(row =>
                    row.Evidence.References.Count != evidence.References.Count
                    || row.Evidence.References.Keys.Any(index => !evidence.References.ContainsKey(index))))
                    names = await entities.ReadUniqueQualityReferenceNamesAsync(q.SetId, nameCandidates, catalogTypes, types, ct);
                foreach (var match in CompatibleCoverage(evidence, candidates, names))
                    Score(match.DocumentId, match.Material, match.Covered);
            }

            if (bestScore >= Threshold)
                result.Add(new LinkSuggestion(material.Key, material.Name, bestDoc, docNames[bestDoc], Math.Round(bestScore, 2)));

            void Score(Guid doc, HashSet<string> materialTokens, HashSet<string> covered)
            {
                if (materialTokens.Count == 0 || !docNames.ContainsKey(doc)) return;
                var score = (double)materialTokens.Count(covered.Contains) / materialTokens.Count;
                if (score <= bestScore) return;
                bestScore = score;
                bestDoc = doc;
            }
        }
        return result.OrderByDescending(row => row.Score).ToList();

        KeyEvidence ReadEvidence(string key)
        {
            var references = new Dictionary<int, Guid>();
            var text = new Dictionary<int, string[]>();
            var uuids = new Dictionary<int, string>();
            var parts = key.Split(IdentityKey.Separator);
            for (var index = 0; index < parts.Length; index++)
            {
                var isUuid = Guid.TryParse(parts[index], out var id);
                if (isUuid && !textSlots.Contains(index) && !textUuids.Contains((index, id)))
                {
                    if (unitIds.Contains(id)) parts[index] = "";
                    else references.Add(index, id);
                }
                else if (textUnitSlots.Contains(index)) parts[index] = "";
                else if (isUuid) uuids.Add(index, parts[index]);
                else
                    text.Add(index, Splitter.Split(parts[index].ToLower(CultureInfo.InvariantCulture))
                        .Where(token => token.Length >= 2).ToArray());
            }
            return new(parts, references, text, uuids);
        }
    }

    private sealed record HistoryRow(Guid DocumentId, KeyEvidence Evidence);

    private sealed record KeyEvidence(string[] Parts, Dictionary<int, Guid> References,
        Dictionary<int, string[]> Text, Dictionary<int, string> Uuids)
    {
        public (string References, string Uuids) Signature { get; } =
            (ReferenceSignature(References), UuidSignature(Uuids));
        public HashSet<string> Tokens { get; } = Text.Values.SelectMany(tokens => tokens).ToHashSet();

        public HashSet<string> TokensOutside(IReadOnlyDictionary<int, Guid> qualifiers) => Text
            .Where(pair => !qualifiers.ContainsKey(pair.Key)).SelectMany(pair => pair.Value).ToHashSet();
    }

    private static IEnumerable<(Guid DocumentId, HashSet<string> Material, HashSet<string> Covered)>
        CompatibleCoverage(KeyEvidence material, IEnumerable<HistoryRow> candidates,
            IReadOnlyDictionary<(int Slot, Guid Id), IReadOnlySet<string>>? names)
    {
        var coverage = new Dictionary<(Guid DocumentId, string References, string Uuids),
            (HashSet<string> Material, HashSet<string> Covered)>();
        foreach (var (documentId, previous) in candidates)
        {
            var qualifiers = new Dictionary<int, Guid>(material.References);
            if (!AddMatchingReferences(material, previous, qualifiers, names)
                || !AddMatchingReferences(previous, material, qualifiers, names)) continue;
            if (!AllowUuidSlots(material, previous, qualifiers) || !AllowUuidSlots(previous, material, qualifiers)) continue;
            var uuids = UuidSignature(previous.Uuids.Where(pair => !qualifiers.ContainsKey(pair.Key)));
            var group = (documentId, ReferenceSignature(qualifiers), uuids);
            if (!coverage.TryGetValue(group, out var entry))
                coverage[group] = entry = (material.TokensOutside(qualifiers), []);
            entry.Covered.UnionWith(previous.TokensOutside(qualifiers));
        }
        return coverage.Select(pair => (pair.Key.DocumentId, pair.Value.Material, pair.Value.Covered));
    }

    private static bool AllowUuidSlots(KeyEvidence owner, KeyEvidence other, IReadOnlyDictionary<int, Guid> qualifiers)
    {
        foreach (var (index, uuid) in owner.Uuids)
        {
            if (qualifiers.ContainsKey(index)) continue;
            var otherValue = other.Parts.ElementAtOrDefault(index);
            if (!string.IsNullOrEmpty(otherValue) && uuid != other.Uuids.GetValueOrDefault(index)) return false;
        }
        return true;
    }

    private static bool AddMatchingReferences(KeyEvidence owner, KeyEvidence other, Dictionary<int, Guid> qualifiers,
        IReadOnlyDictionary<(int Slot, Guid Id), IReadOnlySet<string>>? names)
    {
        foreach (var (index, id) in owner.References)
        {
            if (other.References.TryGetValue(index, out var otherId))
            {
                if (id != otherId) return false;
            }
            else if (names is null || !names.TryGetValue((index, id), out var uniqueNames)
                || other.Parts.ElementAtOrDefault(index) is not { } part || !uniqueNames.Contains(part))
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
