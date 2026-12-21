using BHS.CRG.Application.Generation;

namespace BHS.CRG.Application.QualityDocs;

public sealed partial class SuggestLinksFromHistoryHandler
{
    private async Task<(HistoryProbe[] Probes, HistoryRow[] History, ReferenceEvidence Schema,
        IReadOnlyDictionary<QualityReferenceNameKey, IReadOnlySet<string>> Aliases)> ResolveCatalogNamesAsync(
        Guid setId, HistoryProbe[] probes, HistoryRow[] history, ReferenceEvidence schema, CancellationToken ct)
    {
        var earlier = new Lazy<EarlierNameCandidates>(() => new(NameCandidateRows(probes, history, schema), schema));
        var active = probes.Where(probe => !probe.Best.IsComplete(probe.Evidence)
            || probe.Best.Order > 0 && earlier.Value.HasCandidate(probe.Evidence, probe.Best.DocumentId, probe.Best.Order))
            .ToHashSet();
        var aliases = new Dictionary<QualityReferenceNameKey, IReadOnlySet<string>>();
        if (active.Count == 0) return (probes, history, schema, aliases);

        var current = active.Select(probe => probe.Evidence).ToArray();
        var currentTokens = current.SelectMany(MatchTokens).ToHashSet();
        var previous = history.Select(row => row.Evidence).Where(row => currentTokens.Overlaps(MatchTokens(row))).ToArray();
        var previousTokens = previous.SelectMany(MatchTokens).ToHashSet();
        var comparable = current.Where(row => previousTokens.Overlaps(MatchTokens(row))).ToArray();
        var requests = RequestedNames(previous, comparable, schema).Concat(RequestedNames(comparable, previous, schema)).ToHashSet();
        if (requests.Count == 0) return (probes, history, schema, aliases);

        var families = RequestedFamilies(requests, previous.Concat(comparable), schema);
        var requestedNames = requests.Select(request => request.Name).ToHashSet();
        var rows = families.Length == 0 ? [] : await entities.ReadQualityCatalogNamesAsync(setId, families,
            requestedNames, schema.Types, ct);
        var names = new CatalogNames(rows, requestedNames, families.ToHashSet(), schema);

        var resolvedHistory = new List<HistoryRow>(history.Length);
        var documentsWithExcludedRows = new HashSet<Guid>();
        foreach (var row in history)
        {
            if (ResolveCatalogNameEvidence(row.Evidence, names) is { } resolved)
                resolvedHistory.Add(row with { Evidence = resolved });
            else documentsWithExcludedRows.Add(row.DocumentId);
        }

        var resolvedProbes = new List<HistoryProbe>(probes.Length);
        var rescored = new List<HistoryProbe>(active.Count);
        foreach (var probe in probes)
        {
            // Уже прочитанные имена относятся и к строкам, которые не запускали поиск.
            if (ResolveCatalogNameEvidence(probe.Evidence, names) is not { } resolved) continue;
            if (ReferenceEquals(resolved, probe.Evidence) && !active.Contains(probe)
                && !documentsWithExcludedRows.Contains(probe.Best.DocumentId))
            {
                resolvedProbes.Add(probe);
                continue;
            }
            var updated = probe with { Evidence = resolved, Best = probe.Best.Fresh(), CompareCompatible = true };
            resolvedProbes.Add(updated);
            rescored.Add(updated);
        }
        var orderedHistory = resolvedHistory.ToArray();
        AddAliases(aliases, rescored, orderedHistory, names);
        return (resolvedProbes.ToArray(), orderedHistory, names.Schema, aliases);
    }

    private static IEnumerable<HistoryRow> NameCandidateRows(HistoryProbe[] probes, HistoryRow[] history, ReferenceEvidence schema)
    {
        var complete = probes.Where(probe => probe.Best.Order > 0 && probe.Best.IsComplete(probe.Evidence)).ToArray();
        var referenceSlots = complete.SelectMany(probe => probe.Evidence.References.Keys).ToHashSet();
        var aliasSlots = complete.SelectMany(probe => CatalogNameSlots(probe.Evidence, schema).Select(pair => pair.Slot)).ToHashSet();
        // Строки с одними известными UUID не участвуют в повторном сравнении без алиаса в запросе.
        return history.Where(row => row.Evidence.NameTargets.Count > 0
                || CatalogNameSlots(row.Evidence, schema).Any(pair => referenceSlots.Contains(pair.Slot))
                || row.Evidence.Names().Any(name => referenceSlots.Contains(name.Slot))
                || row.Evidence.References.Keys.Any(aliasSlots.Contains));
    }

    internal sealed class EarlierNameCandidates(IEnumerable<HistoryRow> history, ReferenceEvidence schema)
    {
        private readonly Dictionary<string, FixedLiteralIndex> byToken = history
            .SelectMany(row => MatchTokens(row.Evidence).Distinct().Select(token => (token, row)))
            .GroupBy(pair => pair.token, pair => pair.row)
            .ToDictionary(group => group.Key, group => new FixedLiteralIndex(group, schema));

        public bool HasCandidate(KeyEvidence evidence, Guid winningDocument, int beforeOrder)
        {
            var literals = FixedLiterals(evidence, schema);
            return MatchTokens(evidence).Distinct()
                .Where(byToken.ContainsKey).SelectMany(token => byToken[token].Find(evidence, literals, beforeOrder))
                .Distinct().Any(row => row.DocumentId != winningDocument && CouldUseCatalogName(evidence, row.Evidence, schema));
        }
    }

    private static bool CouldUseCatalogName(KeyEvidence current, KeyEvidence previous, ReferenceEvidence schema) =>
        previous.NameTargets.Count > 0 && previous.Signature == current.Signature
        || current.References.Keys.Any(slot => previous.NameAt(slot) is not null)
        || CatalogNameSlots(previous, schema).Any(pair => current.References.ContainsKey(pair.Slot))
        || CatalogNameSlots(current, schema).Any(pair => previous.References.ContainsKey(pair.Slot) || previous.NameAt(pair.Slot) is not null);

    private static void AddAliases(Dictionary<QualityReferenceNameKey, IReadOnlySet<string>> aliases,
        IEnumerable<HistoryProbe> rescored, HistoryRow[] history, CatalogNames names)
    {
        var pending = rescored.Select(probe => probe.Evidence).ToArray();
        var historical = history.Select(row => row.Evidence).ToArray();
        foreach (var key in ReferencesOppositeNames(historical, pending, names.Schema)
                     .Concat(ReferencesOppositeNames(pending, historical, names.Schema)).Distinct())
        {
            var unique = names.UniqueAliases(key);
            if (unique.Count > 0) aliases.Add(key, unique);
        }
    }

    private static IEnumerable<string> MatchTokens(KeyEvidence evidence) =>
        evidence.CandidateTokens.Concat(evidence.PossibleText.Values.SelectMany(words => words));

    private static IEnumerable<NamedSlot> RequestedNames(KeyEvidence[] source, KeyEvidence[] opposite, ReferenceEvidence schema)
    {
        var referenceSlots = opposite.SelectMany(row => row.References.Where(pair => schema.ReferenceTypes.ContainsKey(pair.Value))
            .Select(pair => pair.Key).Concat(CatalogNameSlots(row, schema).Select(pair => pair.Slot))).ToHashSet();
        foreach (var row in source)
        {
            foreach (var (slot, target) in CatalogNameSlots(row, schema))
                yield return new(slot, target, row.SourceParts[slot]);
            foreach (var (slot, name) in row.Names().Where(part => referenceSlots.Contains(part.Slot)))
                yield return new(slot, schema.NameTarget(slot, row.MaterialTypeId), name);
        }
    }

    private static IEnumerable<(int Slot, Guid? Target)> CatalogNameSlots(KeyEvidence key, ReferenceEvidence schema)
    {
        foreach (var (slot, target) in key.NameTargets) yield return (slot, target);
        var hasDeclaredShape = key.MaterialTypeId is { } type && schema.Slots.TypedShapes.ContainsKey(type);
        // Отсутствующий UUID остаётся пригодным для точного сравнения. После него проверяем прежнее имя.
        foreach (var (slot, id) in key.References)
        {
            if (schema.ReferenceTypes.ContainsKey(id)) continue;
            if (key.CatalogTargets.TryGetValue(slot, out var target)) yield return (slot, target);
            else if (!hasDeclaredShape && schema.Slots.CatalogTypes.ContainsKey(slot)) yield return (slot, null);
        }
    }

    private static Guid[] RequestedFamilies(IReadOnlySet<NamedSlot> requests, IEnumerable<KeyEvidence> evidence, ReferenceEvidence schema)
    {
        var flat = requests.Where(request => request.Target is null).Select(request => request.Slot).ToHashSet();
        var targets = requests.Select(request => request.Target).OfType<Guid>()
            .Concat(schema.Slots.CatalogTypes.Where(pair => flat.Contains(pair.Key)).SelectMany(pair => pair.Value)).ToHashSet();
        var fallback = flat.Where(slot => !schema.Slots.CatalogTypes.ContainsKey(slot)).ToHashSet();
        var roots = evidence.SelectMany(row => row.References).Where(pair => fallback.Contains(pair.Key))
            .Select(pair => schema.ReferenceTypes.GetValueOrDefault(pair.Value)).Where(type => type != Guid.Empty)
            .Distinct().Select(schema.TypeRoot).ToHashSet();
        return schema.Types.Keys.Where(type => schema.NameTargetChain(type).OfType<Guid>().Any(targets.Contains)
            || roots.Count > 0 && roots.Contains(schema.TypeRoot(type))).ToArray();
    }

    private static KeyEvidence? ResolveCatalogNameEvidence(KeyEvidence evidence, CatalogNames names)
    {
        Dictionary<int, Guid>? resolved = null;
        foreach (var (slot, target) in CatalogNameSlots(evidence, names.Schema))
        {
            var raw = evidence.SourceParts[slot];
            var cards = names.InTarget(slot, target, raw);
            // Несколько карточек не подтверждают исходный UUID для одностороннего сравнения.
            if (cards.Count > 1) return null;
            if (cards.Count == 0)
            {
                if (target is { } declared && evidence.NameTargets.ContainsKey(slot)
                    && Guid.TryParse(raw, out var id) && names.Schema.IsForeignReference(id, declared)) return null;
                continue;
            }
            resolved ??= ReadUuids(evidence.SourceParts);
            resolved[slot] = cards[0].Id;
        }
        if (resolved is null) return evidence;
        var shapes = ShapesFor(evidence.SourceParts, resolved, names.Schema, evidence.MaterialTypeId);
        var normalized = ReadEvidence(evidence.SourceParts, resolved, shapes, names.Schema, evidence.Roles);
        return normalized with
        {
            // Разрешённая единица исчезает из References, но исходная ссылка остаётся вариантом сравнения.
            OriginalReferences = evidence.References.Where(pair => resolved.TryGetValue(pair.Key, out var card)
                && card != pair.Value).ToDictionary(),
        };
    }

    private static (KeyEvidence Current, KeyEvidence Previous)? PreserveSharedOriginalReferences(
        KeyEvidence current, KeyEvidence previous, ReferenceEvidence schema)
    {
        if (current.OriginalReferences.Count == 0 && previous.OriginalReferences.Count == 0) return (current, previous);
        // Возвращаем исходный UUID только при одностороннем разрешении алиаса.
        var shared = current.OriginalReferences.Keys.Union(previous.OriginalReferences.Keys)
            .Where(slot => current.ReferenceAt(slot) != previous.ReferenceAt(slot)
                && current.SharesOneSidedOriginalReference(previous, slot))
            .ToDictionary(slot => slot, current.OriginalReferenceAt);
        if (shared.Count == 0) return (current, previous);
        var originalCurrent = UseOriginalReferences(current, shared, schema);
        var originalPrevious = UseOriginalReferences(previous, shared, schema);
        return originalCurrent is not null && originalPrevious is not null
            && schema.CompatibleCatalogTargets(originalCurrent.CatalogTargets, originalPrevious.CatalogTargets)
            ? (originalCurrent, originalPrevious) : null;
    }

    private static KeyEvidence? UseOriginalReferences(KeyEvidence evidence, Dictionary<int, Guid> shared, ReferenceEvidence schema)
    {
        if (shared.All(pair => evidence.ReferenceAt(pair.Key) == pair.Value)) return evidence;
        // Единица уже могла распознаться по имени и поэтому отсутствовать среди References.
        var uuids = evidence.CopyUuids();
        foreach (var (slot, id) in shared) uuids[slot] = id;
        var shapes = ShapesFor(evidence.SourceParts, uuids, schema, evidence.MaterialTypeId);
        var projected = ReadEvidence(evidence.SourceParts, uuids, shapes, schema, evidence.Roles);
        return shared.All(pair => projected.ReferenceAt(pair.Key) == pair.Value) ? projected : null;
    }

    private static IEnumerable<QualityReferenceNameKey> ReferencesOppositeNames(IEnumerable<KeyEvidence> references,
        IEnumerable<KeyEvidence> names, ReferenceEvidence schema)
    {
        var targets = names.SelectMany(row => row.Names()
                .Select(part => (part.Slot, Target: schema.NameTarget(part.Slot, row.MaterialTypeId))))
            .ToHashSet();
        if (targets.Count == 0) yield break;
        foreach (var (slot, id) in references.SelectMany(row => row.References).Distinct())
        {
            if (!schema.ReferenceTypes.TryGetValue(id, out var actual)) continue;
            foreach (var target in schema.NameTargetChain(actual))
                if (targets.Contains((slot, target))) yield return new(slot, id, target);
        }
    }

    private readonly record struct NamedSlot(int Slot, Guid? Target, string Name);

    private sealed class CatalogNames(IReadOnlyList<QualityCatalogMatch> rows, IReadOnlySet<string> requestedNames,
        HashSet<Guid> readTypes, ReferenceEvidence source)
    {
        private readonly ILookup<string, QualityCatalogMatch> byName = rows.ToLookup(row => row.Name);
        private readonly ILookup<Guid, string> byCard = rows.ToLookup(row => row.Id, row => row.Name);
        private readonly Dictionary<NamedSlot, IReadOnlyList<QualityCatalogMatch>> scoped = [];
        private readonly Dictionary<(int Slot, Guid? Target), HashSet<Guid>> families = [];
        private readonly Dictionary<Guid, bool> coveredRoots = [];

        public ReferenceEvidence Schema { get; } = WithCatalogTypes(rows, source);

        public IReadOnlyList<QualityCatalogMatch> InTarget(int slot, Guid? target, string name)
        {
            var key = new NamedSlot(slot, target, name);
            if (!requestedNames.Contains(name)) return [];
            if (!scoped.TryGetValue(key, out var cards))
            {
                // Запрос читает все сочетания имени и типа. Узкая цель пригодна, если прочитана целиком.
                var family = Family(slot, target);
                scoped[key] = cards = family.IsSubsetOf(readTypes)
                    ? byName[name].Where(row => family.Contains(row.TypeId)).Take(2).ToArray() : [];
            }
            return cards;
        }

        public IReadOnlySet<string> UniqueAliases(QualityReferenceNameKey key) => byCard[key.Id]
            .Where(name => IsUniqueAlias(key, name)).ToHashSet();

        private bool IsUniqueAlias(QualityReferenceNameKey key, string name)
        {
            if (key.Target is not null || Schema.Slots.CatalogTypes.ContainsKey(key.Slot))
                return InTarget(key.Slot, key.Target, name) is [var card] && card.Id == key.Id;

            var root = Schema.TypeRoot(Schema.ReferenceTypes[key.Id]);
            if (!coveredRoots.TryGetValue(root, out var covered))
                coveredRoots[root] = covered = Schema.Types.Keys.Where(id => Schema.TypeRoot(id) == root).All(readTypes.Contains);
            return covered && !byName[name].Any(row => row.Id != key.Id && Schema.TypeRoot(row.TypeId) == root);
        }

        private HashSet<Guid> Family(int slot, Guid? target)
        {
            // Объявленная цель не зависит от позиции в ключе.
            var key = (target is null ? slot : -1, target);
            if (!families.TryGetValue(key, out var family))
            {
                HashSet<Guid> choices = target is { } declared ? [declared] : Schema.Slots.CatalogTypes[slot];
                families[key] = family = Schema.Types.Keys.Where(id =>
                    Schema.NameTargetChain(id).OfType<Guid>().Any(choices.Contains)).ToHashSet();
            }
            return family;
        }

        private static ReferenceEvidence WithCatalogTypes(IEnumerable<QualityCatalogMatch> rows, ReferenceEvidence source)
        {
            var types = new Dictionary<Guid, Guid>(source.ReferenceTypes);
            foreach (var row in rows) types.TryAdd(row.Id, row.TypeId);
            return source with { ReferenceTypes = types };
        }
    }
}
