using BHS.CRG.Application.Generation;

namespace BHS.CRG.Application.QualityDocs;

public sealed partial class SuggestLinksFromHistoryHandler
{
    private async Task<(HistoryProbe[] Probes, HistoryRow[] History, ReferenceEvidence Schema,
        IReadOnlyDictionary<QualityReferenceNameKey, IReadOnlySet<string>> Aliases)> ResolveCatalogNamesAsync(
        Guid setId, HistoryProbe[] probes, HistoryRow[] history, ReferenceEvidence schema, CancellationToken ct)
    {
        var byToken = new Lazy<ILookup<string, HistoryRow>>(() => IndexNameCandidates(probes, history, schema));
        var active = probes.Where(probe => !probe.Best.IsComplete(probe.Evidence)
            || HasEarlierNameCandidate(probe, byToken, schema))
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
        var rows = families.Length == 0 ? [] : await entities.ReadQualityCatalogNamesAsync(setId, families,
            requests.Select(request => request.Name).ToHashSet(), schema.Types, ct);
        var names = new CatalogNames(rows, requests, schema);

        var resolvedProbes = new List<HistoryProbe>(probes.Length);
        var rescored = new List<HistoryProbe>(active.Count);
        foreach (var probe in probes)
        {
            if (!active.Contains(probe)) resolvedProbes.Add(probe);
            else if (ResolveCatalogNameEvidence(probe.Evidence, names) is { } resolved)
            {
                var updated = probe with { Evidence = resolved, CompareCompatible = true };
                resolvedProbes.Add(updated);
                rescored.Add(updated);
            }
        }
        var resolvedHistory = new List<HistoryRow>(history.Length);
        foreach (var row in history)
            if (ResolveCatalogNameEvidence(row.Evidence, names) is { } resolved)
                resolvedHistory.Add(row with { Evidence = resolved });

        var orderedHistory = resolvedHistory.ToArray();
        ScoreExactCoverage(rescored.ToArray(), orderedHistory, names.Schema);
        AddAliases(aliases, rescored, orderedHistory, names);
        return (resolvedProbes.ToArray(), orderedHistory, names.Schema, aliases);
    }

    private static ILookup<string, HistoryRow> IndexNameCandidates(HistoryProbe[] probes, HistoryRow[] history, ReferenceEvidence schema)
    {
        var complete = probes.Where(probe => probe.Best.Order > 0 && probe.Best.IsComplete(probe.Evidence)).ToArray();
        var referenceSlots = complete.SelectMany(probe => probe.Evidence.References.Keys).ToHashSet();
        var aliasSlots = complete.SelectMany(probe => CatalogNameSlots(probe.Evidence, schema).Select(pair => pair.Slot)).ToHashSet();
        // Строки с одними известными UUID не участвуют в повторном сравнении без алиаса в запросе.
        return history.Where(row => row.Evidence.NameTargets.Count > 0
                || CatalogNameSlots(row.Evidence, schema).Any(pair => referenceSlots.Contains(pair.Slot))
                || row.Evidence.Names().Any(name => referenceSlots.Contains(name.Slot))
                || row.Evidence.References.Keys.Any(aliasSlots.Contains))
            .SelectMany(row => MatchTokens(row.Evidence).Distinct().Select(token => (token, row)))
            .ToLookup(pair => pair.token, pair => pair.row);
    }

    private static bool HasEarlierNameCandidate(HistoryProbe probe, Lazy<ILookup<string, HistoryRow>> byToken, ReferenceEvidence schema)
    {
        if (probe.Best.Order == 0) return false;
        var evidence = probe.Evidence;
        return MatchTokens(evidence).Distinct().SelectMany(token => byToken.Value[token].TakeWhile(row => row.Order < probe.Best.Order))
            .Distinct().Any(row => row.DocumentId != probe.Best.DocumentId
                && schema.CompatibleCatalogTargets(evidence.CatalogTargets, row.Evidence.CatalogTargets)
                && !HasConflictingFixedLiterals(evidence, row.Evidence, schema)
                && CouldUseCatalogName(evidence, row.Evidence, schema));
    }

    private static bool HasConflictingFixedLiterals(KeyEvidence current, KeyEvidence previous, ReferenceEvidence schema) =>
        current.Literals.Any(pair => previous.Literals.TryGetValue(pair.Key, out var other) && other != pair.Value
            && IsFixedLiteral(current, pair.Key, schema) && IsFixedLiteral(previous, pair.Key, schema));

    private static bool IsFixedLiteral(KeyEvidence evidence, int slot, ReferenceEvidence schema) =>
        evidence.Roles?.ConfirmsArticle(slot) == true
        || schema.Slots.DeclaredField(slot, evidence.MaterialTypeId) is { Text: true, Unit: false, Reference: false }
        || schema.Slots.Text.Contains(slot) && !schema.Slots.Units.Contains(slot);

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

    private static HistoryProbe[] ProbesWithoutCompetingSpellings(HistoryProbe[] probes, HistoryRow[] storedHistory,
        ReferenceEvidence schema)
    {
        // Разные написания могут обозначать разные карточки. Проверяем их до оценки только у строк,
        // которые могли бы совпасть по сохранённым ссылкам и дать покрытие сертификата.
        var spellings = new Lazy<ILookup<(string References, int Slot, string Token), (string Raw, IEnumerable<KeyEvidence> Rows)>>(() =>
            storedHistory.SelectMany(row => UnresolvedReferenceSpellings(row.Evidence, schema)
                    .Select(part => (part.Slot, part.Token, part.Raw, row.Evidence)))
                .GroupBy(part => (part.Evidence.Signature.References, part.Slot, part.Token, part.Raw), part => part.Evidence)
                .ToLookup(group => (group.Key.References, group.Key.Slot, group.Key.Token),
                    group => (group.Key.Raw, (IEnumerable<KeyEvidence>)group)));
        return probes.Where(probe => probe.Evidence.NameTargets.Count == 0 && !HasCompetingSpelling(probe.Evidence)).ToArray();

        bool HasCompetingSpelling(KeyEvidence evidence) => UnresolvedReferenceSpellings(evidence, schema)
            .Any(part => spellings.Value[(evidence.Signature.References, part.Slot, part.Token)]
                .Any(group => group.Raw != part.Raw && group.Rows.Any(previous =>
                    schema.CompatibleCatalogTargets(evidence.CatalogTargets, previous.CatalogTargets)
                    && !HasConflictingFixedLiterals(evidence, previous, schema))));
    }

    private static IEnumerable<(int Slot, string Token, string Raw)> UnresolvedReferenceSpellings(
        KeyEvidence evidence, ReferenceEvidence schema) => CatalogNameSlots(evidence, schema)
        .Where(part => evidence.References.ContainsKey(part.Slot))
        .SelectMany(part => MatchTokens(evidence).Distinct().Select(token => (part.Slot, token, evidence.SourceParts[part.Slot])));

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
            if (cards.Count != 1)
            {
                if (target is { } declared && evidence.NameTargets.ContainsKey(slot) && (cards.Count > 1
                        || Guid.TryParse(raw, out var id) && names.Schema.IsForeignReference(id, declared))) return null;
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

    private sealed class CatalogNames(IReadOnlyList<QualityCatalogMatch> rows, IReadOnlySet<NamedSlot> requests, ReferenceEvidence source)
    {
        private readonly ILookup<string, QualityCatalogMatch> byName = rows.ToLookup(row => row.Name);
        private readonly ILookup<Guid, string> byCard = rows.ToLookup(row => row.Id, row => row.Name);
        private readonly Dictionary<NamedSlot, IReadOnlyList<QualityCatalogMatch>> scoped = [];
        private readonly Dictionary<int, HashSet<Guid>> slotFamilies = [];

        public ReferenceEvidence Schema { get; } = WithCatalogTypes(rows, source);

        public IReadOnlyList<QualityCatalogMatch> InTarget(int slot, Guid? target, string name)
        {
            var key = new NamedSlot(slot, target, name);
            if (!requests.Contains(key)) return [];
            if (!scoped.TryGetValue(key, out var cards))
                scoped[key] = cards = byName[name].Where(row => target is { } declared
                    ? Schema.MatchesAliasTarget(row.Id, declared) : SlotFamily(slot).Contains(row.TypeId)).Take(2).ToArray();
            return cards;
        }

        public IReadOnlySet<string> UniqueAliases(QualityReferenceNameKey key) => byCard[key.Id]
            .Where(name => requests.Contains(new(key.Slot, key.Target, name)) && IsUniqueAlias(key, name)).ToHashSet();

        private bool IsUniqueAlias(QualityReferenceNameKey key, string name)
        {
            if (key.Target is not null || Schema.Slots.CatalogTypes.ContainsKey(key.Slot))
                return InTarget(key.Slot, key.Target, name) is [var card] && card.Id == key.Id;

            var type = Schema.ReferenceTypes[key.Id];
            var root = Schema.TypeRoot(type);
            return !byName[name].Any(row => row.Id != key.Id && Schema.TypeRoot(row.TypeId) == root);
        }

        private HashSet<Guid> SlotFamily(int slot)
        {
            if (!slotFamilies.TryGetValue(slot, out var family))
            {
                var choices = Schema.Slots.CatalogTypes[slot];
                slotFamilies[slot] = family = Schema.Types.Keys.Where(id =>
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
