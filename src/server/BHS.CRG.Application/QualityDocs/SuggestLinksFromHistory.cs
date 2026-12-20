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

    public async ValueTask<IReadOnlyList<LinkSuggestion>> Handle(SuggestLinksFromHistoryQuery q, CancellationToken cancellationToken)
    {
        var set = await setRepo.GetByIdAsync(q.SetId, cancellationToken);
        if (set is null) return [];
        var section = await sectionRepo.GetByIdAsync(set.SectionId, cancellationToken);
        var constructionId = section?.ConstructionId ?? Guid.Empty;
        var links = await linkRepo.FindAsync(link =>
            link.Scope == CatalogScope.Set && link.ScopeId == q.SetId ||
            link.Scope == CatalogScope.Section && link.ScopeId == set.SectionId ||
            link.Scope == CatalogScope.Construction && link.ScopeId == constructionId ||
            link.Scope == CatalogScope.System, cancellationToken);
        if (links.Count == 0) return [];

        // Перекрытая связь не даёт покрытие истории для этого комплекта.
        var effectiveLinks = links.OrderBy(link => link.Scope).ThenBy(link => link.Id)
            .Select(link => (Key: IdentityKey.Canonicalize(link.MaterialKey), link.QualityDocumentId))
            .DistinctBy(link => link.Key).ToArray();
        var linkedKeys = effectiveLinks.Select(link => link.Key).ToHashSet();
        var materials = q.Materials.Select(material => material with { Key = IdentityKey.Canonicalize(material.Key) })
            .Where(material => !IdentityKey.IsEmpty(material.Key) && !linkedKeys.Contains(material.Key)).ToArray();
        if (materials.Length == 0) return [];

        var types = await typeRepo.GetAllAsync(cancellationToken);
        var referenceEvidence = await ReadReferencesAsync(q.SetId,
            linkedKeys.Concat(materials.Select(material => material.Key)), types, cancellationToken);
        var history = effectiveLinks.Select(link =>
            new HistoryRow(link.QualityDocumentId, ReadEvidence(link.Key, referenceEvidence))).ToArray();
        var docIds = history.Select(row => row.DocumentId).Distinct().ToArray();
        var docs = await docRepo.FindAsync(doc => docIds.Contains(doc.Id), cancellationToken);

        return await SuggestAsync(q.SetId, materials, history, referenceEvidence, types, docs, cancellationToken);
    }

    private async Task<IReadOnlyList<LinkSuggestion>> SuggestAsync(Guid setId, SuggestMaterial[] materials, HistoryRow[] history,
        ReferenceEvidence references, IReadOnlyList<DocumentType> types, IReadOnlyList<QualityDocument> docs, CancellationToken ct)
    {
        var exactCoverage = history.GroupBy(row => (row.Evidence.Signature, row.DocumentId))
            .ToLookup(group => group.Key.Signature, group => new DocumentCoverage(group.Key.DocumentId,
                group.SelectMany(row => row.Evidence.Tokens).ToHashSet()));
        var canBridgeFromHistory = references.NameCandidates.Count > 0 || history.Any(row => row.Evidence.Literals.Count > 0);
        var docNames = docs.ToDictionary(doc => doc.Id, doc => doc.DisplayName);
        // Сначала отсеиваем группы с уже учтённым составом ссылок, затем перебираем их строки.
        var byToken = new Lazy<ILookup<string, ((string References, string Literals) Signature, HistoryRow[] Rows)>>(() =>
            history.SelectMany(row => row.Evidence.Tokens.Select(token => (token, row)))
                .GroupBy(pair => (pair.token, pair.row.Evidence.Signature), pair => pair.row)
                .ToLookup(group => group.Key.token, group => (group.Key.Signature, group.ToArray())));
        IReadOnlyDictionary<(int Slot, Guid Id), IReadOnlySet<string>>? names = null;
        var result = new List<LinkSuggestion>();
        var probes = materials.Select(material => (Material: material, Evidence: ReadEvidence(material.Key, references)))
            .Where(probe => probe.Evidence.Tokens.Count > 0);
        foreach (var (material, evidence) in probes)
        {
            var best = new BestMatch(docNames);
            best.ScoreExact(evidence.Tokens, exactCoverage[evidence.Signature]);
            if (best.Value < 1 && (canBridgeFromHistory || evidence.Literals.Count > 0))
            {
                var candidates = evidence.Tokens.SelectMany(token => byToken.Value[token])
                    .Where(group => group.Signature != evidence.Signature).SelectMany(group => group.Rows).Distinct().ToArray();
                if (names is null && references.NameCandidates.Count > 0 && candidates.Any(row => DifferentReferenceSlots(evidence, row.Evidence)))
                    names = await entities.ReadUniqueQualityReferenceNamesAsync(setId, references.NameCandidates,
                        references.Slots.CatalogTypes, types, ct);
                foreach (var match in CompatibleCoverage(evidence, candidates, names))
                    best.Score(match.DocumentId, match.Material, match.Covered);
            }

            if (best.Value >= Threshold)
                result.Add(new LinkSuggestion(material.Key, material.Name, best.DocumentId,
                    docNames[best.DocumentId], Math.Round(best.Value, 2)));
        }
        return result.OrderByDescending(row => row.Score).ToList();
    }

    private async Task<ReferenceEvidence> ReadReferencesAsync(Guid setId, IEnumerable<string> keys,
        IReadOnlyList<DocumentType> types, CancellationToken ct)
    {
        var typesById = types.ToDictionary(type => type.Id);
        var unitTypes = CoreDirectories.KnownUnitTypes(types);
        var slots = MaterialIdentity.HistorySlotsOf(types, unitTypes);
        var positions = keys.SelectMany(key => key.Split(IdentityKey.Separator)
                .Select((part, slot) => (Slot: slot, Id: Guid.TryParse(part, out var id) ? (Guid?)id : null)))
            .Where(position => position.Id.HasValue && !slots.Text.Contains(position.Slot))
            .Select(position => (position.Slot, Id: position.Id!.Value)).Distinct().ToArray();
        var ids = positions.Select(position => position.Id).Where(id => id != Guid.Empty).Distinct().ToArray();
        var records = ids.Length == 0 ? null : await entities.ReadQualityReferencesAsync(setId, ids, typesById, ct);
        // В смешанной позиции UUID может оказаться текстом, если подходящей видимой карточки нет.
        var textUuids = positions.Where(position => slots.Mixed.Contains(position.Slot) &&
            (records?.GetValueOrDefault(position.Id) is not { } entry ||
             slots.CatalogTypes.TryGetValue(position.Slot, out var targets) && !targets.Any(target =>
                 DocumentTypeSchemaReader.IsSameOrDescendant(entry.TypeId, target, typesById)))).ToHashSet();
        var unitIds = records?.Where(pair => unitTypes.Contains(pair.Value.TypeId)).Select(pair => pair.Key).ToHashSet() ?? [];
        var nameCandidates = records is null ? [] : positions
            .Where(position => !textUuids.Contains(position) && !unitIds.Contains(position.Id) && records.ContainsKey(position.Id))
            .ToDictionary(position => position, position => records[position.Id]);
        return new(slots, textUuids, unitIds, nameCandidates);
    }

    private static KeyEvidence ReadEvidence(string key, ReferenceEvidence schema)
    {
        var references = new Dictionary<int, Guid>();
        var text = new Dictionary<int, string[]>();
        var literals = new Dictionary<int, string>();
        var parts = key.Split(IdentityKey.Separator);
        var populated = schema.Slots.SharedText.Count == 0 ? [] : Enumerable.Range(0, Math.Min(schema.Slots.Count, parts.Length))
            .Where(index => parts[index].Length > 0).ToArray();
        for (var index = 0; index < parts.Length; index++)
        {
            var part = parts[index];
            if (part.Length == 0) continue;
            var isUuid = Guid.TryParse(part, out var id);
            if (isUuid && !schema.Slots.Text.Contains(index) && !schema.TextUuids.Contains((index, id)))
            {
                if (schema.UnitIds.Contains(id)) parts[index] = "";
                else references.Add(index, id);
                continue;
            }

            switch (schema.Slots.TextKind(index, populated))
            {
                case MaterialIdentity.HistoryTextKind.Unit:
                    parts[index] = "";
                    break;
                case MaterialIdentity.HistoryTextKind.Ambiguous:
                    // Неоднозначный текст не даёт баллов и не подставляется как имя карточки.
                    literals.Add(index, part);
                    parts[index] = "";
                    break;
                case MaterialIdentity.HistoryTextKind.Product when isUuid:
                    literals.Add(index, part);
                    break;
                default:
                    text.Add(index, Splitter.Split(part.ToLower(CultureInfo.InvariantCulture))
                        .Where(token => token.Length >= 2).ToArray());
                    break;
            }
        }
        return new(parts, references, text, literals);
    }

    private static bool DifferentReferenceSlots(KeyEvidence left, KeyEvidence right) =>
        left.References.Count != right.References.Count || right.References.Keys.Any(index => !left.References.ContainsKey(index));

    private sealed record ReferenceEvidence(MaterialIdentity.HistorySlots Slots, HashSet<(int Slot, Guid Id)> TextUuids,
        HashSet<Guid> UnitIds, Dictionary<(int Slot, Guid Id), QualityReferenceInfo> NameCandidates);

    private sealed record DocumentCoverage(Guid DocumentId, HashSet<string> Tokens);

    private sealed class BestMatch(IReadOnlyDictionary<Guid, string> docNames)
    {
        public Guid DocumentId { get; private set; }
        public double Value { get; private set; }

        public void ScoreExact(HashSet<string> material, IEnumerable<DocumentCoverage> matches)
        {
            foreach (var match in matches)
                Score(match.DocumentId, material, match.Tokens);
        }

        public void Score(Guid doc, HashSet<string> materialTokens, HashSet<string> covered)
        {
            if (materialTokens.Count == 0 || !docNames.ContainsKey(doc)) return;
            var score = (double)materialTokens.Count(covered.Contains) / materialTokens.Count;
            if (score <= Value) return;
            Value = score;
            DocumentId = doc;
        }
    }

    private sealed record HistoryRow(Guid DocumentId, KeyEvidence Evidence);

    private sealed record KeyEvidence(string[] Parts, Dictionary<int, Guid> References,
        Dictionary<int, string[]> Text, Dictionary<int, string> Literals)
    {
        public (string References, string Literals) Signature { get; } =
            (ReferenceSignature(References), LiteralSignature(Literals));
        public HashSet<string> Tokens { get; } = Text.Values.SelectMany(tokens => tokens).ToHashSet();

        public HashSet<string> TokensOutside(IReadOnlyDictionary<int, Guid> qualifiers) => Text
            .Where(pair => !qualifiers.ContainsKey(pair.Key)).SelectMany(pair => pair.Value).ToHashSet();
    }

    private static IEnumerable<(Guid DocumentId, HashSet<string> Material, HashSet<string> Covered)>
        CompatibleCoverage(KeyEvidence material, IEnumerable<HistoryRow> candidates,
            IReadOnlyDictionary<(int Slot, Guid Id), IReadOnlySet<string>>? names)
    {
        var coverage = new Dictionary<(Guid DocumentId, string References, string Literals),
            (HashSet<string> Material, HashSet<string> Covered)>();
        foreach (var (documentId, previous) in candidates)
        {
            var qualifiers = new Dictionary<int, Guid>(material.References);
            if (!AddMatchingReferences(material, previous, qualifiers, names)
                || !AddMatchingReferences(previous, material, qualifiers, names)) continue;
            if (!AllowLiteralSlots(material, previous, qualifiers) || !AllowLiteralSlots(previous, material, qualifiers)) continue;
            var literals = LiteralSignature(previous.Literals.Where(pair => !qualifiers.ContainsKey(pair.Key)));
            var group = (documentId, ReferenceSignature(qualifiers), literals);
            if (!coverage.TryGetValue(group, out var entry))
                coverage[group] = entry = (material.TokensOutside(qualifiers), []);
            entry.Covered.UnionWith(previous.TokensOutside(qualifiers));
        }
        return coverage.Select(pair => (pair.Key.DocumentId, pair.Value.Material, pair.Value.Covered));
    }

    private static bool AllowLiteralSlots(KeyEvidence owner, KeyEvidence other, IReadOnlyDictionary<int, Guid> qualifiers)
    {
        foreach (var (index, literal) in owner.Literals)
        {
            if (qualifiers.ContainsKey(index)) continue;
            var otherValue = other.Literals.GetValueOrDefault(index) ?? other.Parts.ElementAtOrDefault(index);
            if (!string.IsNullOrEmpty(otherValue) && literal != other.Literals.GetValueOrDefault(index)) return false;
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

    private static string LiteralSignature(IEnumerable<KeyValuePair<int, string>> literals) =>
        string.Join("|", literals.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key}:{pair.Value.Length}:{pair.Value}"));
}
