using System.Globalization;
using System.Text.RegularExpressions;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Generation;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using Mediator;

namespace BHS.CRG.Application.QualityDocs;

/// <summary>Подбор по истории с учётом ссылочных компонентов ключа.</summary>
public record SuggestLinksFromHistoryQuery(Guid SetId, IReadOnlyList<SuggestMaterial> Materials)
    : IRequest<IReadOnlyList<LinkSuggestion>>;

public sealed partial class SuggestLinksFromHistoryHandler(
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
        var docNames = docs.ToDictionary(doc => doc.Id, doc => doc.DisplayName);
        var probes = materials.Select(material =>
        {
            var evidence = ReadEvidence(material.Key, references);
            var best = new BestMatch(docNames);
            best.ScoreExact(evidence.Tokens, exactCoverage[evidence.Signature]);
            return (Material: material, Evidence: evidence, Best: best);
        }).ToArray();
        var previousKeys = history.Select(row => row.Evidence);
        var currentKeys = probes.Where(probe => probe.Best.Value < 1).Select(probe => probe.Evidence);
        var nameCandidates = ReferencesOppositeNames(previousKeys, currentKeys).Concat(ReferencesOppositeNames(currentKeys, previousKeys))
            .Where(pair => references.ReferenceTypes.ContainsKey(pair.Id)).Distinct()
            .ToDictionary(pair => pair, pair => references.ReferenceTypes[pair.Id]);
        var names = nameCandidates.Count == 0 ? new Dictionary<(int Slot, Guid Id), IReadOnlySet<string>>()
            : await entities.ReadUniqueQualityReferenceNamesAsync(setId, nameCandidates, references.Slots.CatalogTypes, types, ct);
        var canBridgeFromHistory = names.Count > 0 || history.Any(row => row.Evidence.Literals.Count > 0);
        var candidateIndex = new Lazy<HistoryCandidateIndex>(() =>
        {
            var stableTextSlots = previousKeys.Concat(currentKeys).SelectMany(evidence => evidence.Literals.Keys)
                .Where(slot => references.Slots.Text.Contains(slot) && !references.Slots.Units.Contains(slot)).ToHashSet();
            return new(history, names, stableTextSlots);
        });
        var result = new List<LinkSuggestion>();
        foreach (var (material, evidence, best) in probes)
        {
            if (best.Value < 1 && (canBridgeFromHistory || evidence.Literals.Count > 0))
            {
                var candidates = candidateIndex.Value.Find(evidence);
                foreach (var match in CompatibleCoverage(evidence, candidates, names, references))
                    best.Score(match.DocumentId, match.Material, match.Covered);
            }

            if (best.Value >= Threshold)
                result.Add(new LinkSuggestion(material.Key, material.Name, best.DocumentId,
                    docNames[best.DocumentId], Math.Round(best.Value, 2)));
        }
        return result.OrderByDescending(row => row.Score).ToList();
    }

    private static IEnumerable<(int Slot, Guid Id)> ReferencesOppositeNames(IEnumerable<KeyEvidence> references,
        IEnumerable<KeyEvidence> names)
    {
        var slots = names.SelectMany(row => row.Names()).Select(part => part.Slot).ToHashSet();
        return references.SelectMany(row => row.References).Where(pair => slots.Contains(pair.Key))
            .Select(pair => (pair.Key, pair.Value));
    }

    private async Task<ReferenceEvidence> ReadReferencesAsync(Guid setId, IEnumerable<string> keys,
        IReadOnlyList<DocumentType> types, CancellationToken ct)
    {
        var typesById = types.ToDictionary(type => type.Id);
        var unitTypes = CoreDirectories.KnownUnitTypes(types);
        var slots = MaterialIdentity.HistorySlotsOf(types, unitTypes);
        var ids = keys.SelectMany(key => key.Split(IdentityKey.Separator)
                .Select((part, slot) => (Slot: slot, Id: Guid.TryParse(part, out var id) ? (Guid?)id : null)))
            .Where(position => position.Id is { } id && id != Guid.Empty && !slots.Text.Contains(position.Slot))
            .Select(position => position.Id!.Value).Distinct().ToArray();
        var referenceTypes = ids.Length == 0 ? new Dictionary<Guid, Guid>()
            : await entities.ReadQualityReferenceTypesAsync(setId, ids, ct);
        return new(slots, typesById, unitTypes, referenceTypes);
    }

    private static KeyEvidence ReadEvidence(string key, ReferenceEvidence schema)
    {
        var parts = key.Split(IdentityKey.Separator);
        var uuids = ReadUuids(parts);
        return ReadEvidence(parts, uuids, ShapesFor(parts, uuids, schema), schema);
    }

    private static KeyEvidence ReadEvidence(string[] sourceParts, Dictionary<int, Guid> uuids,
        Dictionary<int, MaterialIdentity.HistoryField>[] shapes, ReferenceEvidence schema)
    {
        var references = new Dictionary<int, Guid>();
        var text = new Dictionary<int, string[]>();
        var possibleText = new Dictionary<int, string[]>();
        var literals = new Dictionary<int, string>();
        var requiredLiterals = new Dictionary<int, string>();
        var parts = (string[])sourceParts.Clone();
        for (var index = 0; index < parts.Length; index++)
        {
            var part = parts[index];
            if (part.Length == 0) continue;
            var kind = ClassifyPart(index, uuids, shapes, schema);
            if (kind != HistoryPart.Text && schema.Slots.SharedText.Contains(index) && !uuids.ContainsKey(index))
                possibleText.Add(index, Tokenize(part));
            switch (kind)
            {
                case HistoryPart.Reference:
                    references.Add(index, uuids[index]);
                    break;
                case HistoryPart.Unit:
                    parts[index] = "";
                    break;
                case HistoryPart.RequiredLiteral:
                    // Неизвестную роль подтверждает только то же значение на той же позиции.
                    requiredLiterals.Add(index, part);
                    parts[index] = "";
                    break;
                case HistoryPart.Literal:
                    literals.Add(index, part);
                    break;
                default:
                    text.Add(index, Tokenize(part));
                    break;
            }
        }
        return new(parts, references, text, literals, KeyEvidence.LiteralSignature(requiredLiterals))
            { SourceParts = sourceParts, PossibleText = possibleText };
    }

    private static string[] Tokenize(string part) => Splitter.Split(part.ToLower(CultureInfo.InvariantCulture))
        .Where(token => token.Length >= 2).ToArray();

    private enum HistoryPart { Text, Unit, Reference, Literal, RequiredLiteral }

    private static HistoryPart ClassifyPart(int slot, Dictionary<int, Guid> uuids,
        Dictionary<int, MaterialIdentity.HistoryField>[] shapes, ReferenceEvidence schema)
    {
        var isUuid = uuids.TryGetValue(slot, out var id);
        var typeId = schema.ReferenceTypes.TryGetValue(id, out var actualType) ? (Guid?)actualType : null;
        if (schema.Slots.IsUnitSlot(slot, shapes)
            && (typeId is null || schema.Slots.MatchesReferenceTarget(slot, typeId.Value, schema.Types))) return HistoryPart.Unit;
        var uuidKind = isUuid ? schema.Slots.UuidKind(slot, typeId, shapes, schema.Types) : MaterialIdentity.HistoryUuidKind.Text;
        if (uuidKind == MaterialIdentity.HistoryUuidKind.Reference)
            return typeId is { } known && schema.UnitTypes.Contains(known) ? HistoryPart.Unit : HistoryPart.Reference;
        return schema.Slots.TextKind(slot, uuidKind, shapes) switch
        {
            MaterialIdentity.HistoryTextKind.Unit => HistoryPart.Unit,
            MaterialIdentity.HistoryTextKind.Ambiguous => HistoryPart.RequiredLiteral,
            _ => isUuid ? HistoryPart.Literal : HistoryPart.Text,
        };
    }

    private static Dictionary<int, Guid> ReadUuids(string[] parts) => parts
        .Select((part, slot) => (Slot: slot, Id: Guid.TryParse(part, out var id) ? (Guid?)id : null))
        .Where(pair => pair.Id.HasValue).ToDictionary(pair => pair.Slot, pair => pair.Id!.Value);

    private static Dictionary<int, MaterialIdentity.HistoryField>[] ShapesFor(string[] parts,
        IReadOnlyDictionary<int, Guid> uuids, ReferenceEvidence schema, bool inferNames = false)
    {
        if (!inferNames && schema.Slots.SharedText.Count == 0 && !uuids.Keys.Any(schema.Slots.Mixed.Contains)) return [];
        var populated = Enumerable.Range(0, Math.Min(schema.Slots.Count, parts.Length))
            .Where(index => parts[index].Length > 0).ToArray();
        var observedTypes = uuids.Where(pair => pair.Key < schema.Slots.Count && !schema.Slots.Text.Contains(pair.Key)
                && schema.ReferenceTypes.ContainsKey(pair.Value))
            .ToDictionary(pair => pair.Key, pair => schema.ReferenceTypes[pair.Value]);
        return schema.Slots.CompatibleShapes(populated, observedTypes, schema.Types);
    }

    private sealed record ReferenceEvidence(MaterialIdentity.HistorySlots Slots, IReadOnlyDictionary<Guid, DocumentType> Types,
        IReadOnlySet<Guid> UnitTypes, IReadOnlyDictionary<Guid, Guid> ReferenceTypes);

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

    internal sealed record HistoryRow(Guid DocumentId, KeyEvidence Evidence);

    internal sealed record KeyEvidence(string[] Parts, Dictionary<int, Guid> References,
        Dictionary<int, string[]> Text, Dictionary<int, string> Literals, string RequiredLiteralSignature)
    {
        public string[] SourceParts { get; init; } = Parts;
        public Dictionary<int, string[]> PossibleText { get; init; } = [];
        public (string Required, string References, string Literals) Signature { get; } =
            (RequiredLiteralSignature, ReferenceSignature(References), LiteralSignature(Literals));
        public string ReferenceSlots { get; } = string.Join(",", References.Keys.Order());
        public HashSet<string> Tokens { get; } = Text.Values.SelectMany(tokens => tokens).ToHashSet();

        public string? NameAt(int slot)
        {
            var raw = SourceParts.ElementAtOrDefault(slot);
            if (string.IsNullOrEmpty(raw) || References.ContainsKey(slot)) return null;
            return Guid.TryParse(raw, out _) && string.IsNullOrEmpty(Parts[slot]) ? null : raw;
        }

        public IEnumerable<(int Slot, string Name)> Names() => Enumerable.Range(0, SourceParts.Length)
            .Select(slot => (Slot: slot, Name: NameAt(slot))).Where(part => part.Name is not null)
            .Select(part => (part.Slot, part.Name!));

        public IEnumerable<string> TokensOutsideName(int slot) => Text.Concat(PossibleText)
            .Where(pair => pair.Key != slot).SelectMany(pair => pair.Value).Distinct();

        internal static string LiteralSignature(IEnumerable<KeyValuePair<int, string>> literals) =>
            string.Join("|", literals.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key}:{pair.Value.Length}:{pair.Value}"));

        private static string ReferenceSignature(IReadOnlyDictionary<int, Guid> references) =>
            string.Join("|", references.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key}:{pair.Value:D}"));
    }

    private static IEnumerable<(Guid DocumentId, HashSet<string> Material, HashSet<string> Covered)>
        CompatibleCoverage(KeyEvidence material, IEnumerable<HistoryRow> candidates,
            IReadOnlyDictionary<(int Slot, Guid Id), IReadOnlySet<string>> names, ReferenceEvidence schema)
    {
        var coverage = new Dictionary<(Guid DocumentId, string References, string Required, string Literals),
            (HashSet<string> Material, HashSet<string> Covered)>();
        foreach (var (documentId, previous) in candidates)
        {
            if (MatchEvidence(material, previous, names, schema) is not { } match) continue;
            var group = (documentId, match.Material.Signature.References,
                match.Material.RequiredLiteralSignature, match.Previous.Signature.Literals);
            if (!coverage.TryGetValue(group, out var entry))
                coverage[group] = entry = (match.Material.Tokens, []);
            entry.Covered.UnionWith(match.Previous.Tokens);
        }
        return coverage.Select(pair => (pair.Key.DocumentId, pair.Value.Material, pair.Value.Covered));
    }

    private static (KeyEvidence Material, KeyEvidence Previous)? MatchEvidence(KeyEvidence material, KeyEvidence previous,
        IReadOnlyDictionary<(int Slot, Guid Id), IReadOnlySet<string>> names, ReferenceEvidence schema)
    {
        var qualifiers = new Dictionary<int, Guid>(material.References);
        if (!AddMatchingReferences(material, previous, qualifiers, names)
            || !AddMatchingReferences(previous, material, qualifiers, names)) return null;
        var current = ReadWithConfirmedNames(material, qualifiers, schema);
        var historical = ReadWithConfirmedNames(previous, qualifiers, schema);
        if (current is null || historical is null || current.RequiredLiteralSignature != historical.RequiredLiteralSignature)
            return null;
        return AllowLiteralSlots(current, historical, qualifiers) && AllowLiteralSlots(historical, current, qualifiers)
            ? (current, historical) : null;
    }

    private static KeyEvidence? ReadWithConfirmedNames(KeyEvidence evidence, Dictionary<int, Guid> qualifiers, ReferenceEvidence schema)
    {
        if (qualifiers.Count == evidence.References.Count) return evidence;
        var inferred = qualifiers.Where(pair => !evidence.References.ContainsKey(pair.Key)).ToArray();
        var uuids = ResolveIndependentNames(evidence.SourceParts, inferred, schema);
        if (uuids is null) return null;

        var shapes = ShapesFor(evidence.SourceParts, uuids, schema, inferNames: true);
        var declared = inferred.Select(pair => pair.Key).Where(slot => schema.Slots.CatalogTypes.ContainsKey(slot)
            || schema.Slots.Mixed.Contains(slot)).ToArray();
        if (declared.Length > 0)
        {
            shapes = shapes.Where(shape => declared.All(slot => shape.GetValueOrDefault(slot) is { Reference: true, Unit: false })).ToArray();
            if (shapes.Length == 0) return null;
        }
        var resolved = ReadEvidence(evidence.SourceParts, uuids, shapes, schema);
        return qualifiers.All(pair => resolved.References.TryGetValue(pair.Key, out var id) && id == pair.Value) ? resolved : null;
    }

    private static Dictionary<int, Guid>? ResolveIndependentNames(string[] parts, KeyValuePair<int, Guid>[] inferred,
        ReferenceEvidence schema)
    {
        var uuids = ReadUuids(parts);
        var possibleUnits = inferred.Where(pair => schema.Slots.Units.Contains(pair.Key)).ToArray();
        if (possibleUnits.Length > 0)
        {
            // Имена, которые могут быть единицами, не служат доказательством друг для друга.
            var originalShapes = ShapesFor(parts, uuids, schema, inferNames: true);
            var ambiguous = possibleUnits.Where(pair => UnitIsPossible(pair.Key, originalShapes)).ToArray();
            var ambiguousSlots = ambiguous.Select(pair => pair.Key).ToHashSet();
            foreach (var (slot, id) in inferred.Where(pair => !ambiguousSlots.Contains(pair.Key))) uuids[slot] = id;
            var independentShapes = ShapesFor(parts, uuids, schema, inferNames: true);
            if (ambiguous.Any(pair => UnitIsPossible(pair.Key, independentShapes))) return null;
        }
        foreach (var (slot, id) in inferred) uuids[slot] = id;
        return uuids;
    }

    private static bool UnitIsPossible(int slot, Dictionary<int, MaterialIdentity.HistoryField>[] shapes) =>
        shapes.Length == 0 || shapes.Any(shape => shape.GetValueOrDefault(slot).Unit);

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
        IReadOnlyDictionary<(int Slot, Guid Id), IReadOnlySet<string>> names)
    {
        foreach (var (index, id) in owner.References)
        {
            if (other.References.TryGetValue(index, out var otherId))
            {
                if (id != otherId) return false;
            }
            else if (!names.TryGetValue((index, id), out var uniqueNames)
                || other.NameAt(index) is not { } part || !uniqueNames.Contains(part))
                return false;
            qualifiers[index] = id;
        }
        return true;
    }

}
