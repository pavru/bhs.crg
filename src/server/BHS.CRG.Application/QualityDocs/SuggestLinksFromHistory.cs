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

public sealed partial class SuggestLinksFromHistoryHandler(
    IRepository<DocumentSet> setRepo,
    IRepository<Section> sectionRepo,
    IRepository<MaterialQualityLink> linkRepo,
    IMaterialLinkHistory linkHistory,
    IRepository<QualityDocument> docRepo,
    IRepository<DocumentType> typeRepo,
    IEntityResolver entities
) : IRequestHandler<SuggestLinksFromHistoryQuery, IReadOnlyList<LinkSuggestion>>
{
    private const double Threshold = 0.6;
    private static readonly IReadOnlyDictionary<QualityReferenceNameKey, IReadOnlySet<string>> NoAliases =
        new Dictionary<QualityReferenceNameKey, IReadOnlySet<string>>();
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
            .Select(link => (Key: IdentityKey.Canonicalize(link.MaterialKey), link.Id, link.QualityDocumentId))
            .DistinctBy(link => link.Key).ToArray();
        var linkedKeys = effectiveLinks.Select(link => link.Key).ToHashSet();
        var materials = q.Materials.Select(material => material with { Key = IdentityKey.Canonicalize(material.Key) })
            .Where(material => !IdentityKey.IsEmpty(material.Key) && !linkedKeys.Contains(material.Key)).ToArray();
        if (materials.Length == 0) return [];

        var types = await typeRepo.GetAllAsync(cancellationToken);
        var articleRoles = new MaterialLinkSnapshotBuilder(types);
        var snapshots = await linkHistory.ReadAsync(effectiveLinks.Select(link => link.Id), cancellationToken);
        var historyKeys = effectiveLinks.Select(link =>
        {
            var snapshot = snapshots.GetValueOrDefault(link.Id);
            var roles = snapshot?.ArticleSlots is null ? ReadRoles(link.Key, snapshot?.MaterialTypeId, articleRoles) : snapshot;
            return (link.Key, link.QualityDocumentId, Roles: roles);
        }).ToArray();
        var probes = materials.Select(material => (Material: material,
            Roles: ReadRoles(material.Key, material.MaterialTypeId, articleRoles))).ToArray();
        var referenceEvidence = await ReadReferencesAsync(q.SetId, historyKeys.Select(link => (link.Key, link.Roles))
            .Concat(probes.Select(probe => (probe.Material.Key, probe.Roles))), types, cancellationToken);
        var history = historyKeys.Select((link, order) => new HistoryRow(link.QualityDocumentId,
            ReadEvidence(link.Key, referenceEvidence, link.Roles), order)).ToArray();
        var docIds = history.Select(row => row.DocumentId).Distinct().ToArray();
        var docs = await docRepo.FindAsync(doc => docIds.Contains(doc.Id), cancellationToken);

        return await SuggestAsync(q.SetId, probes, history, referenceEvidence, docs, cancellationToken);
    }

    private async Task<IReadOnlyList<LinkSuggestion>> SuggestAsync(Guid setId,
        (SuggestMaterial Material, MaterialLinkSnapshot? Roles)[] materials, HistoryRow[] history,
        ReferenceEvidence references, IReadOnlyList<QualityDocument> docs, CancellationToken ct)
    {
        var docNames = docs.ToDictionary(doc => doc.Id, doc => doc.DisplayName);
        var probes = materials.Select(probe => new HistoryProbe(probe.Material,
            ReadEvidence(probe.Material.Key, references, probe.Roles), new BestMatch(docNames))).ToArray();
        var storedHistory = history.Where(row => row.Evidence.NameTargets.Count == 0).ToArray();
        // Разные написания одного отсутствующего UUID могут оказаться алиасами разных карточек.
        var spellings = new Lazy<ILookup<(int Slot, Guid Id), string>>(() => storedHistory
            .SelectMany(row => UnresolvedReferenceSpellings(row.Evidence, references)).Distinct()
            .ToLookup(part => (part.Slot, part.Id), part => part.Raw));
        var storedProbes = probes.Where(probe => probe.Evidence.NameTargets.Count == 0
            && !UnresolvedReferenceSpellings(probe.Evidence, references)
                .Any(part => spellings.Value[(part.Slot, part.Id)].Any(raw => raw != part.Raw))).ToArray();
        ScoreStoredCoverage(storedProbes, storedHistory, references);
        var (resolvedProbes, resolvedHistory, schema, names) = await ResolveCatalogNamesAsync(setId, probes, history,
            references, ct);
        return FindSuggestions(resolvedProbes, resolvedHistory, schema, docNames, names);
    }

    private static IReadOnlyList<LinkSuggestion> FindSuggestions(HistoryProbe[] probes, HistoryRow[] history,
        ReferenceEvidence references, IReadOnlyDictionary<Guid, string> docNames,
        IReadOnlyDictionary<QualityReferenceNameKey, IReadOnlySet<string>> names)
    {
        var canBridgeFromHistory = names.Count > 0 || history.Any(row => row.Evidence.Literals.Count > 0
            || row.Evidence.OriginalReferences.Count > 0);
        var hasDeferredNames = history.Any(row => row.Evidence.NameTargets.Count > 0);
        var candidateIndex = new Lazy<HistoryCandidateIndex>(() => new(history, names, references));
        var result = new List<LinkSuggestion>();
        foreach (var probe in probes)
        {
            var (material, evidence, best) = probe;
            var complete = best.IsComplete(evidence);
            var needsCompatibilityCheck = probe.CompareCompatible ? !complete || best.Order > 0
                : !complete && (hasDeferredNames || evidence.NameTargets.Count > 0);
            if (needsCompatibilityCheck
                && (canBridgeFromHistory || evidence.Literals.Count > 0 || evidence.OriginalReferences.Count > 0))
                ScoreCompatibleCoverage(probe, candidateIndex.Value, names, references);

            if (best.Value >= Threshold)
                result.Add(new LinkSuggestion(material.Key, material.Name, best.DocumentId,
                    docNames[best.DocumentId], Math.Round(best.Value, 2)));
        }
        return result.OrderByDescending(row => row.Score).ToList();
    }

    private static void ScoreStoredCoverage(HistoryProbe[] probes, HistoryRow[] history, ReferenceEvidence schema)
    {
        ScoreExactCoverage(probes, history, schema);
        var hasLiterals = history.Any(row => row.Evidence.Literals.Count > 0);
        var index = new Lazy<HistoryCandidateIndex>(() => new(history, NoAliases, schema));
        // Совместимые сохранённые ключи учитываем до чтения имён и независимо от наличия алиасов.
        foreach (var probe in probes)
            if ((hasLiterals || probe.Evidence.Literals.Count > 0)
                && (!probe.Best.IsComplete(probe.Evidence) || probe.Best.Order > 0))
                ScoreCompatibleCoverage(probe, index.Value, NoAliases, schema);
    }

    private static void ScoreExactCoverage(HistoryProbe[] probes, HistoryRow[] history, ReferenceEvidence schema)
    {
        var coverage = history.GroupBy(row => (row.Evidence.Signature, row.DocumentId,
                row.Evidence.ArticleSignature, row.Evidence.CatalogTargetSignature))
            .ToLookup(group => group.Key.Signature, group => new DocumentCoverage(group.First(),
                group.SelectMany(row => row.Evidence.Tokens).ToHashSet()));
        foreach (var group in probes.GroupBy(probe => (probe.Evidence.Signature, probe.Evidence.CatalogTargetSignature)))
        {
            var targets = group.First().Evidence.CatalogTargets;
            // Объединяем покрытие сертификата после отсечения несовместимых справочников.
            var compatible = coverage[group.Key.Signature]
                .Where(match => schema.CompatibleCatalogTargets(targets, match.FirstRow.Evidence.CatalogTargets))
                .GroupBy(match => (match.FirstRow.DocumentId, match.FirstRow.Evidence.ArticleSignature));
            foreach (var matches in compatible)
            {
                var first = matches.First();
                var covered = matches.Count() == 1 ? first.Tokens : matches.SelectMany(match => match.Tokens).ToHashSet();
                foreach (var probe in group)
                    probe.Best.Score(first.FirstRow.DocumentId, probe.Evidence.Tokens, covered,
                        MatchedArticles(probe.Evidence, first.FirstRow.Evidence.Articles), first.FirstRow.Order);
            }
        }
    }

    private static MaterialLinkSnapshot? ReadRoles(string key, Guid? typeId, MaterialLinkSnapshotBuilder roles)
    {
        if (MaterialLinkSnapshotBuilder.ContainsUuid(key)) return roles.Capture(key, typeId);
        return typeId.HasValue ? new(typeId, null) : null;
    }

    private async Task<ReferenceEvidence> ReadReferencesAsync(Guid setId, IEnumerable<(string Key, MaterialLinkSnapshot? Roles)> keys,
        IReadOnlyList<DocumentType> types, CancellationToken ct)
    {
        var typesById = types.ToDictionary(type => type.Id);
        var unitTypes = CoreDirectories.KnownUnitTypes(types);
        var slots = MaterialIdentity.HistorySlotsOf(types, unitTypes);
        var ids = keys.SelectMany(key => ReadUuids(key.Key.Split(IdentityKey.Separator))
                .Where(pair => pair.Value != Guid.Empty && slots.MayBeReference(pair.Key, key.Roles))
                .Select(pair => pair.Value))
            .Distinct().ToArray();
        var referenceTypes = ids.Length == 0 ? new Dictionary<Guid, Guid>()
            : await entities.ReadQualityReferenceTypesAsync(setId, ids, ct);
        return new(slots, typesById, unitTypes, referenceTypes);
    }

    internal static KeyEvidence ReadEvidence(string key, ReferenceEvidence schema, MaterialLinkSnapshot? roles = null)
    {
        var parts = key.Split(IdentityKey.Separator);
        var uuids = ReadUuids(parts);
        return ReadEvidence(parts, uuids, ShapesFor(parts, uuids, schema, roles?.MaterialTypeId), schema, roles);
    }

    private static KeyEvidence ReadEvidence(string[] sourceParts, Dictionary<int, Guid> uuids,
        Dictionary<int, MaterialIdentity.HistoryField>[] shapes, ReferenceEvidence schema, MaterialLinkSnapshot? roles)
    {
        var references = new Dictionary<int, Guid>();
        var text = new Dictionary<int, string[]>();
        var possibleText = new Dictionary<int, string[]>();
        var literals = new Dictionary<int, string>();
        var requiredLiterals = new Dictionary<int, string>();
        var articleValues = new Dictionary<int, string>();
        var nameTargets = new Dictionary<int, Guid>();
        var catalogTargets = new Dictionary<int, Guid>();
        var parts = (string[])sourceParts.Clone();
        var declaredShape = roles?.MaterialTypeId is { } id ? schema.Slots.TypedShapes.GetValueOrDefault(id) : null;
        for (var index = 0; index < parts.Length; index++)
        {
            var part = parts[index];
            if (part.Length == 0) continue;
            var uuid = uuids.TryGetValue(index, out var value) ? (Guid?)value : null;
            var field = declaredShape?.GetValueOrDefault(index);
            var nameTarget = field is { Unit: false, Reference: true, Target: { } target } ? (Guid?)target : null;
            var foreign = nameTarget is { } catalog && roles?.ConfirmsArticle(index) != true
                && uuid is { } identifier && schema.IsForeignReference(identifier, catalog);
            var (kind, isArticle) = foreign
                ? (HistoryPart.Text, false) : ClassifyWithArticle(index, uuid, declaredShape, shapes, schema, roles);
            if (isArticle) articleValues.Add(index, part);
            if (nameTarget is { } catalogTarget && kind != HistoryPart.Unit && !isArticle)
            {
                catalogTargets.Add(index, catalogTarget);
                if (foreign || !uuid.HasValue) nameTargets.Add(index, catalogTarget);
            }
            if (IsPossibleText(kind, uuid, declaredShape is not null, schema.Slots, index))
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
        {
            SourceParts = sourceParts, Uuids = uuids, PossibleText = possibleText, Roles = roles, Articles = articleValues,
            NameTargets = nameTargets, CatalogTargets = catalogTargets,
        };
    }

    private static (HistoryPart Kind, bool IsArticle) ClassifyWithArticle(int slot, Guid? uuid,
        Dictionary<int, MaterialIdentity.HistoryField>? declared, Dictionary<int, MaterialIdentity.HistoryField>[] shapes,
        ReferenceEvidence schema, MaterialLinkSnapshot? roles)
    {
        if (uuid.HasValue && roles?.ConfirmsArticle(slot) == true) return (HistoryPart.Literal, true);
        var kind = ClassifyPart(slot, uuid, declared, shapes, schema);
        var candidate = uuid.HasValue && roles?.ArticleSlots?.Contains(slot) == true;
        return candidate && kind is HistoryPart.Literal or HistoryPart.RequiredLiteral
            ? (HistoryPart.Literal, true) : (kind, false);
    }

    private static bool IsPossibleText(HistoryPart kind, Guid? uuid, bool hasDeclaredShape,
        MaterialIdentity.HistorySlots slots, int slot) =>
        kind != HistoryPart.Text && !hasDeclaredShape && !uuid.HasValue && slots.SharedText.Contains(slot);

    private static string[] Tokenize(string part) => Splitter.Split(part.ToLower(CultureInfo.InvariantCulture))
        .Where(token => token.Length >= 2).ToArray();

    private enum HistoryPart { Text, Unit, Reference, Literal, RequiredLiteral }

    private static HistoryPart ClassifyPart(int slot, Guid? uuid, Dictionary<int, MaterialIdentity.HistoryField>? declared,
        Dictionary<int, MaterialIdentity.HistoryField>[] shapes, ReferenceEvidence schema)
    {
        var typeId = uuid is { } id && schema.ReferenceTypes.TryGetValue(id, out var actualType) ? (Guid?)actualType : null;
        if (declared?.GetValueOrDefault(slot) is { } field
            && ClassifyDeclaredPart(field, uuid.HasValue, typeId, schema.UnitTypes) is { } kind)
            return kind;
        if (schema.Slots.IsUnitSlot(slot, shapes)
            && (typeId is null || schema.Slots.MatchesReferenceTarget(slot, typeId.Value, schema.Types))) return HistoryPart.Unit;
        var uuidKind = uuid.HasValue ? schema.Slots.UuidKind(slot, typeId, shapes, schema.Types) : MaterialIdentity.HistoryUuidKind.Text;
        if (uuidKind == MaterialIdentity.HistoryUuidKind.Reference)
            return ReferencePart(typeId, schema.UnitTypes);
        return schema.Slots.TextKind(slot, uuidKind, shapes) switch
        {
            MaterialIdentity.HistoryTextKind.Unit => HistoryPart.Unit,
            MaterialIdentity.HistoryTextKind.Ambiguous => HistoryPart.RequiredLiteral,
            _ => uuid.HasValue ? HistoryPart.Literal : HistoryPart.Text,
        };
    }

    private static HistoryPart? ClassifyDeclaredPart(MaterialIdentity.HistoryField field, bool isUuid, Guid? typeId,
        IReadOnlySet<Guid> unitTypes)
    {
        if (field.Unit) return HistoryPart.Unit;
        if (field.Text) return isUuid ? HistoryPart.Literal : HistoryPart.Text;
        return isUuid && field.Reference ? ReferencePart(typeId, unitTypes) : null;
    }

    private static HistoryPart ReferencePart(Guid? typeId, IReadOnlySet<Guid> unitTypes) =>
        typeId is { } known && unitTypes.Contains(known) ? HistoryPart.Unit : HistoryPart.Reference;

    private static Dictionary<int, Guid> ReadUuids(string[] parts) => parts
        .Select((part, slot) => (Slot: slot, Id: Guid.TryParse(part, out var id) ? (Guid?)id : null))
        .Where(pair => pair.Id.HasValue).ToDictionary(pair => pair.Slot, pair => pair.Id!.Value);

    private static Dictionary<int, MaterialIdentity.HistoryField>[] ShapesFor(string[] parts,
        IReadOnlyDictionary<int, Guid> uuids, ReferenceEvidence schema, Guid? materialType = null, bool inferNames = false)
    {
        if (materialType is { } id && schema.Slots.TypedShapes.TryGetValue(id, out var declared)) return [declared];
        if (!inferNames && schema.Slots.SharedText.Count == 0 && !uuids.Keys.Any(schema.Slots.Mixed.Contains)) return [];
        var populated = schema.Slots.PopulatedPositions(parts);
        var observedTypes = schema.ObservedTypes(uuids).ToDictionary();
        return schema.Slots.CompatibleShapes(populated, observedTypes, schema.Types);
    }

    internal sealed record ReferenceEvidence(MaterialIdentity.HistorySlots Slots, IReadOnlyDictionary<Guid, DocumentType> Types,
        IReadOnlySet<Guid> UnitTypes, IReadOnlyDictionary<Guid, Guid> ReferenceTypes)
    {
        public Guid? NameTarget(int slot, Guid? materialType) => Slots.DeclaredField(slot, materialType)?.Target;

        public bool CompatibleCatalogTargets(IReadOnlyDictionary<int, Guid> left, IReadOnlyDictionary<int, Guid> right) =>
            left.All(pair => !right.TryGetValue(pair.Key, out var other)
                || DocumentTypeSchemaReader.IsSameOrDescendant(pair.Value, other, Types)
                || DocumentTypeSchemaReader.IsSameOrDescendant(other, pair.Value, Types));

        public bool MatchesAliasTarget(Guid id, Guid? target) =>
            target is null || ReferenceTypes.TryGetValue(id, out var actual)
            && DocumentTypeSchemaReader.IsSameOrDescendant(actual, target.Value, Types);

        public bool IsForeignReference(Guid id, Guid target) => ReferenceTypes.TryGetValue(id, out var actual)
            && !DocumentTypeSchemaReader.IsSameOrDescendant(actual, target, Types);

        public IEnumerable<Guid?> NameTargetChain(Guid type)
        {
            yield return null;
            // Та же глубина наследования, что и при проверке цели ссылки.
            for (var depth = 0; depth < 32; depth++)
            {
                yield return type;
                if (Types.GetValueOrDefault(type)?.ParentId is not { } parent) yield break;
                type = parent;
            }
        }

        public Guid TypeRoot(Guid type)
        {
            var visited = new HashSet<Guid> { type };
            while (Types.GetValueOrDefault(type)?.ParentId is { } parent && Types.ContainsKey(parent) && visited.Add(parent))
                type = parent;
            return type;
        }

        public IEnumerable<KeyValuePair<int, Guid>> ObservedTypes(IEnumerable<KeyValuePair<int, Guid>> uuids)
        {
            foreach (var (slot, id) in uuids)
                if (slot < Slots.Count && !Slots.Text.Contains(slot) && ReferenceTypes.TryGetValue(id, out var type))
                    yield return new(slot, type);
        }
    }

    private static int MatchedArticles(KeyEvidence material, IReadOnlyDictionary<int, string> previous) =>
        material.Articles.Count(pair => previous.GetValueOrDefault(pair.Key) == pair.Value);

    private sealed record HistoryProbe(SuggestMaterial Material, KeyEvidence Evidence, BestMatch Best)
    {
        public bool CompareCompatible { get; init; }
    }

    private sealed record DocumentCoverage(HistoryRow FirstRow, HashSet<string> Tokens);

    private sealed class BestMatch(IReadOnlyDictionary<Guid, string> docNames)
    {
        public Guid DocumentId { get; private set; }
        public double Value { get; private set; }
        public int Order { get; private set; } = int.MaxValue;
        private int articles;

        public bool IsComplete(KeyEvidence evidence) => Value >= 1 && articles == evidence.Articles.Count;

        public void Score(Guid doc, HashSet<string> materialTokens, HashSet<string> covered, int matchedArticles, int order)
        {
            var compared = materialTokens.Count + matchedArticles;
            if (compared == 0 || !docNames.ContainsKey(doc) || matchedArticles < articles) return;
            var similarity = (double)(materialTokens.Count(covered.Contains) + matchedArticles) / compared;
            var score = matchedArticles > 0 ? Threshold + (1 - Threshold) * similarity : similarity;
            var comparison = score.CompareTo(Value);
            if (score < Threshold || matchedArticles == articles && (comparison < 0 || comparison == 0 && order >= Order)) return;
            Value = score;
            DocumentId = doc;
            articles = matchedArticles;
            Order = order;
        }
    }

    internal sealed record HistoryRow(Guid DocumentId, KeyEvidence Evidence, int Order = 0);

    internal sealed record KeyEvidence(string[] Parts, Dictionary<int, Guid> References,
        Dictionary<int, string[]> Text, Dictionary<int, string> Literals, string RequiredLiteralSignature)
    {
        public string[] SourceParts { get; init; } = Parts;
        public IReadOnlyDictionary<int, Guid>? Uuids { get; init; }
        public Dictionary<int, string[]> PossibleText { get; init; } = [];
        public MaterialLinkSnapshot? Roles { get; init; }
        public Guid? MaterialTypeId => Roles?.MaterialTypeId;
        public IReadOnlyDictionary<int, string> Articles { get; init; } = new Dictionary<int, string>();
        public IReadOnlyDictionary<int, Guid> NameTargets { get; init; } = new Dictionary<int, Guid>();
        public IReadOnlyDictionary<int, Guid> CatalogTargets { get; init; } = new Dictionary<int, Guid>();
        public IReadOnlyDictionary<int, Guid> OriginalReferences { get; init; } = new Dictionary<int, Guid>();
        public string ArticleSignature => LiteralSignature(Articles);
        public string CatalogTargetSignature => ReferenceSignature(CatalogTargets);
        public (string Required, string References, string Literals) Signature { get; } =
            (RequiredLiteralSignature, ReferenceSignature(References), LiteralSignature(Literals));
        public string ReferenceSlots { get; } = string.Join(",", References.Keys.Order());
        public HashSet<string> Tokens { get; } = Text.Values.SelectMany(tokens => tokens).ToHashSet();
        public IEnumerable<string> CandidateTokens => Tokens.Concat(ArticleTokens());

        public Dictionary<int, Guid> CopyUuids() => Uuids is { } values ? new(values) : ReadUuids(SourceParts);

        public Guid? ReferenceAt(int slot) => References.TryGetValue(slot, out var id) ? id : null;

        public bool TryGetOriginalReference(int slot, out Guid id) =>
            OriginalReferences.TryGetValue(slot, out id) || References.TryGetValue(slot, out id);

        public Guid OriginalReferenceAt(int slot) =>
            OriginalReferences.TryGetValue(slot, out var id) ? id : References[slot];

        private IEnumerable<string> ArticleTokens(int? excludedSlot = null) => Articles
            .Where(pair => pair.Key != excludedSlot).Select(pair => $"{pair.Key}:{pair.Value}");

        public string? NameAt(int slot)
        {
            var raw = SourceParts.ElementAtOrDefault(slot);
            if (string.IsNullOrEmpty(raw) || References.ContainsKey(slot) || Articles.ContainsKey(slot)) return null;
            return Guid.TryParse(raw, out _) && string.IsNullOrEmpty(Parts[slot]) ? null : raw;
        }

        public IEnumerable<(int Slot, string Name)> Names() => Enumerable.Range(0, SourceParts.Length)
            .Select(slot => (Slot: slot, Name: NameAt(slot))).Where(part => part.Name is not null)
            .Select(part => (part.Slot, part.Name!));

        public IEnumerable<string> TokensOutsideName(int slot) => Text.Concat(PossibleText)
            .Where(pair => pair.Key != slot).SelectMany(pair => pair.Value).Concat(ArticleTokens(slot)).Distinct();

        internal static string LiteralSignature(IEnumerable<KeyValuePair<int, string>> literals) =>
            string.Join("|", literals.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key}:{pair.Value.Length}:{pair.Value}"));

        private static string ReferenceSignature(IReadOnlyDictionary<int, Guid> references) =>
            string.Join("|", references.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key}:{pair.Value:D}"));
    }

    private static void ScoreCompatibleCoverage(HistoryProbe probe, HistoryCandidateIndex index,
        IReadOnlyDictionary<QualityReferenceNameKey, IReadOnlySet<string>> names, ReferenceEvidence schema)
    {
        foreach (var match in CompatibleCoverage(probe.Evidence, index.Find(probe.Evidence), names, schema))
            probe.Best.Score(match.DocumentId, match.Material, match.Covered, match.Articles, match.Order);
    }

    private static IEnumerable<(Guid DocumentId, HashSet<string> Material, HashSet<string> Covered, int Articles, int Order)>
        CompatibleCoverage(KeyEvidence material, IEnumerable<HistoryRow> candidates,
            IReadOnlyDictionary<QualityReferenceNameKey, IReadOnlySet<string>> names, ReferenceEvidence schema)
    {
        var coverage = new Dictionary<(Guid DocumentId, string References, string Required, string Literals, int Articles),
            (HashSet<string> Material, HashSet<string> Covered, int Order)>();
        foreach (var (documentId, previous, order) in candidates)
        {
            if (MatchEvidence(material, previous, names, schema) is not { } match) continue;
            var group = (documentId, match.Material.Signature.References,
                match.Material.RequiredLiteralSignature, match.Previous.Signature.Literals,
                MatchedArticles(match.Material, match.Previous.Articles));
            if (!coverage.TryGetValue(group, out var entry))
                entry = (match.Material.Tokens, [], order);
            entry.Covered.UnionWith(match.Previous.Tokens);
            coverage[group] = (entry.Material, entry.Covered, Math.Min(entry.Order, order));
        }
        return coverage.Select(pair => (pair.Key.DocumentId, pair.Value.Material, pair.Value.Covered, pair.Key.Articles, pair.Value.Order));
    }

    private static (KeyEvidence Material, KeyEvidence Previous)? MatchEvidence(KeyEvidence material, KeyEvidence previous,
        IReadOnlyDictionary<QualityReferenceNameKey, IReadOnlySet<string>> names, ReferenceEvidence schema)
    {
        if (!schema.CompatibleCatalogTargets(material.CatalogTargets, previous.CatalogTargets)) return null;
        if (PreserveSharedOriginalReferences(material, previous, schema) is not { } shared) return null;
        (material, previous) = shared;
        var qualifiers = new Dictionary<int, Guid>(material.References);
        if (!AddMatchingReferences(material, previous, qualifiers, names, schema)
            || !AddMatchingReferences(previous, material, qualifiers, names, schema)) return null;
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
        var uuids = ResolveIndependentNames(evidence, inferred, schema);
        if (uuids is null) return null;

        var shapes = ShapesFor(evidence.SourceParts, uuids, schema, evidence.MaterialTypeId, inferNames: true);
        var declared = inferred.Select(pair => pair.Key).Where(slot => schema.Slots.CatalogTypes.ContainsKey(slot)
            || schema.Slots.Mixed.Contains(slot)).ToArray();
        if (declared.Length > 0)
        {
            shapes = shapes.Where(shape => declared.All(slot => shape.GetValueOrDefault(slot) is { Reference: true, Unit: false })).ToArray();
            if (shapes.Length == 0) return null;
        }
        var resolved = ReadEvidence(evidence.SourceParts, uuids, shapes, schema, evidence.Roles);
        return qualifiers.All(pair => resolved.References.TryGetValue(pair.Key, out var id) && id == pair.Value) ? resolved : null;
    }

    private static Dictionary<int, Guid>? ResolveIndependentNames(KeyEvidence evidence, KeyValuePair<int, Guid>[] inferred,
        ReferenceEvidence schema)
    {
        var parts = evidence.SourceParts;
        var uuids = evidence.CopyUuids();
        var possibleUnits = inferred.Where(pair => schema.Slots.Units.Contains(pair.Key)).ToArray();
        if (possibleUnits.Length > 0)
        {
            // Имена, которые могут быть единицами, не служат доказательством друг для друга.
            var originalShapes = ShapesFor(parts, uuids, schema, evidence.MaterialTypeId, inferNames: true);
            var ambiguous = possibleUnits.Where(pair => UnitIsPossible(pair.Key, originalShapes)).ToArray();
            var ambiguousSlots = ambiguous.Select(pair => pair.Key).ToHashSet();
            foreach (var (slot, id) in inferred.Where(pair => !ambiguousSlots.Contains(pair.Key))) uuids[slot] = id;
            var independentShapes = ShapesFor(parts, uuids, schema, evidence.MaterialTypeId, inferNames: true);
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
        IReadOnlyDictionary<QualityReferenceNameKey, IReadOnlySet<string>> names, ReferenceEvidence schema)
    {
        foreach (var (index, id) in owner.References)
        {
            if (other.References.TryGetValue(index, out var otherId))
            {
                if (id != otherId) return false;
            }
            else if (!names.TryGetValue(new(index, id, schema.NameTarget(index, other.MaterialTypeId)), out var uniqueNames)
                || other.NameAt(index) is not { } part || !uniqueNames.Contains(part)
                || !schema.MatchesAliasTarget(id, schema.NameTarget(index, owner.MaterialTypeId)))
                return false;
            qualifiers[index] = id;
        }
        return true;
    }

}
