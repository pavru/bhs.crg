using BHS.CRG.Application.Generation;

namespace BHS.CRG.Application.QualityDocs;

public sealed partial class SuggestLinksFromHistoryHandler
{
    internal sealed class HistoryCandidateIndex
    {
        private static readonly HashSet<int> NoStableTextSlots = [];
        private readonly IReadOnlyDictionary<QualityReferenceNameKey, IReadOnlySet<string>> names;
        private readonly ReferenceEvidence? schema;
        private readonly Dictionary<(string Positions, string ReferenceTypes), (HashSet<int> Text, HashSet<int> References)>
            stableFieldsByShape = [];
        private readonly Dictionary<Guid, HashSet<int>> stableTextByType = [];
        private readonly bool hasHistoryLiterals;
        private readonly Lazy<Dictionary<(string Token, string Required, string References), LiteralBucket>> byToken;
        private readonly Dictionary<((int Slot, string Name, Guid? Target) Name, string Token), AliasBucket> byOldName;
        private readonly Dictionary<(QualityReferenceNameKey Reference, string Token), AliasBucket> byReference;
        private readonly ILookup<(int Slot, string Name, Guid? Target), QualityReferenceNameKey> referencesByName;
        private readonly ILookup<(int Slot, Guid Id), QualityReferenceNameKey> targetsByReference;
        private readonly HashSet<(int Slot, Guid Id)> originalReferenceKeys;
        private readonly Lazy<Dictionary<(int Slot, Guid Id, string Token, bool Original), OriginalReferenceGroup[]>> byOriginalReference;

        public HistoryCandidateIndex(HistoryRow[] history, IReadOnlyDictionary<QualityReferenceNameKey, IReadOnlySet<string>> names,
            ReferenceEvidence? schema = null)
        {
            this.names = names;
            this.schema = schema;
            // Разные UUID в одной позиции исключаем до чтения строк. Подтверждённое имя
            // использует отдельный индекс и может уточнить схему и обязательные позиции ключа.
            hasHistoryLiterals = history.Any(row => row.Evidence.Literals.Count > 0);
            originalReferenceKeys = history.SelectMany(row => row.Evidence.OriginalReferences)
                .Select(pair => (pair.Key, pair.Value)).ToHashSet();
            byOriginalReference = new(() => BuildOriginalReferenceIndex(history));
            byToken = new(() => history.SelectMany(row => row.Evidence.CandidateTokens.Select(token => (Token: token, Row: row)))
                .GroupBy(pair => (pair.Token, pair.Row.Evidence.Signature.Required, pair.Row.Evidence.Signature.References), pair => pair.Row)
                .ToDictionary(group => group.Key, group => new LiteralBucket(group.ToArray())));
            // Цель берётся со стороны имени, даже когда запрос содержит UUID, а имя хранится в истории.
            referencesByName = names.SelectMany(pair => pair.Value.Select(name => (Name: (pair.Key.Slot, name, pair.Key.Target), pair.Key)))
                .ToLookup(pair => pair.Name, pair => pair.Key);
            targetsByReference = names.Keys.ToLookup(key => (key.Slot, key.Id));
            byOldName = history.SelectMany(row => ScopedNames(row.Evidence).Where(referencesByName.Contains)
                    .SelectMany(name => row.Evidence.TokensOutsideName(name.Slot).Select(token => (name, token, row))))
                .GroupBy(pair => (pair.name, pair.token), pair => pair.row)
                .ToDictionary(group => group.Key, group => new AliasBucket(group, StableTextSlots));
            byReference = history.SelectMany(row => ScopedReferences(row.Evidence)
                    .SelectMany(reference => row.Evidence.TokensOutsideName(reference.Slot)
                        .Select(token => (reference, token, row))))
                .GroupBy(pair => (pair.reference, pair.token), pair => pair.row)
                .ToDictionary(group => group.Key, group => new AliasBucket(group, StableTextSlots));
        }

        public HistoryRow[] Find(KeyEvidence material)
        {
            var stored = FindByLiteral(material).Concat(FindByOriginalReference(material));
            if (names.Count == 0) return stored.Distinct().ToArray();
            var stableTextSlots = StableTextSlots(material);
            var oldNames = ScopedReferences(material)
                .SelectMany(reference => names[reference].SelectMany(name => material.TokensOutsideName(reference.Slot)
                    .Select(token => ((reference.Slot, name, reference.Target), token))))
                .SelectMany(name => byOldName.GetValueOrDefault(name)?.Find(material, stableTextSlots) ?? []);
            var namedReferences = ScopedNames(material).SelectMany(name => referencesByName[name]
                    .SelectMany(reference => material.TokensOutsideName(name.Slot).Select(token => (reference, token))))
                .SelectMany(reference => byReference.GetValueOrDefault(reference)?.Find(material, stableTextSlots) ?? []);
            return stored.Concat(oldNames).Concat(namedReferences).Distinct().ToArray();
        }

        private IEnumerable<HistoryRow> FindByOriginalReference(KeyEvidence material)
        {
            if (originalReferenceKeys.Count == 0 && material.OriginalReferences.Count == 0) return [];
            // Общий исходный UUID даёт кандидатов только при совместимости других устойчивых позиций.
            var stored = material.References.Where(pair => !material.OriginalReferences.ContainsKey(pair.Key)
                && originalReferenceKeys.Contains((pair.Key, pair.Value)));
            var keys = stored.Select(pair => (pair.Key, pair.Value, Original: true))
                .Concat(material.OriginalReferences.Select(pair => (pair.Key, pair.Value, Original: false)));
            var stableReferences = StableReferences(material).ToArray();
            var stableLiterals = StableLiterals(material).ToArray();
            return keys.SelectMany(pair => material.CandidateTokens.SelectMany(token =>
                    byOriginalReference.Value.GetValueOrDefault((pair.Key, pair.Value, token, pair.Original)) ?? [])
                .SelectMany(group => group.Find(material, stableReferences, stableLiterals)));
        }

        private Dictionary<(int Slot, Guid Id, string Token, bool Original), OriginalReferenceGroup[]>
            BuildOriginalReferenceIndex(HistoryRow[] history)
        {
            return history.Select(row => (Row: row,
                    ReferenceSlots: StableReferences(row.Evidence).Select(pair => pair.Key).Order().ToArray(),
                    LiteralSlots: StableLiterals(row.Evidence).Select(pair => pair.Key).Order().ToArray()))
                .SelectMany(entry => entry.Row.Evidence.CandidateTokens.SelectMany(token => entry.Row.Evidence.References
                    .Where(pair => !entry.Row.Evidence.OriginalReferences.ContainsKey(pair.Key))
                    .Select(pair => (pair.Key, pair.Value, token, Original: false))
                    .Concat(entry.Row.Evidence.OriginalReferences.Select(pair => (pair.Key, pair.Value, token, Original: true)))
                    .Select(key => (Key: key, entry.Row, entry.ReferenceSlots, entry.LiteralSlots))))
                .GroupBy(entry => entry.Key)
                .ToDictionary(bucket => bucket.Key, bucket => bucket
                    .GroupBy(entry => (string.Join(",", entry.ReferenceSlots), string.Join(",", entry.LiteralSlots)))
                    .Select(group => new OriginalReferenceGroup(group.Select(entry => entry.Row).ToArray(),
                        group.First().ReferenceSlots, group.First().LiteralSlots))
                    .ToArray());
        }

        private IEnumerable<KeyValuePair<int, Guid>> StableReferences(KeyEvidence evidence)
        {
            if (schema is null) return [];
            // При восстановлении соседней ссылки может измениться вывод схемы нетипизированной строки.
            var slots = schema.Slots;
            var inferred = (evidence.MaterialTypeId is not { } type || !slots.TypedShapes.ContainsKey(type))
                && evidence.References.Keys.Any(slot => slots.Mixed.Contains(slot) || slots.SharedText.Contains(slot))
                ? StableSchemaFields(evidence, schema).References : null;
            return evidence.References.Where(pair => slots.DeclaredField(pair.Key, evidence.MaterialTypeId) switch
            {
                { Reference: true } => true,
                null => !slots.Mixed.Contains(pair.Key) && !slots.Units.Contains(pair.Key) || inferred?.Contains(pair.Key) == true,
                _ => false,
            });
        }

        private IEnumerable<KeyValuePair<int, string>> StableLiterals(KeyEvidence evidence)
        {
            if (schema is null || evidence.Literals.Count == 0) return [];
            var stableText = StableTextSlots(evidence);
            return evidence.Literals.Where(pair => stableText.Contains(pair.Key) || IsFixedLiteral(evidence, pair.Key, schema));
        }

        private sealed class OriginalReferenceGroup(HistoryRow[] rows, int[] referenceSlots, int[] literalSlots)
        {
            private readonly Dictionary<(int Slot, Guid Id), HistoryRow[]> byReference = rows
                .SelectMany(row => referenceSlots.Select(slot => (Key: (slot, row.Evidence.References[slot]), Row: row)))
                .GroupBy(entry => entry.Key, entry => entry.Row)
                .ToDictionary(group => group.Key, group => group.ToArray());

            private readonly Dictionary<(int Slot, Guid Id, bool HasAlias), HistoryRow[]> byOriginal = rows
                .SelectMany(row => referenceSlots.Select(slot =>
                    (Key: (slot, row.Evidence.OriginalReferenceAt(slot), row.Evidence.OriginalReferences.ContainsKey(slot)), Row: row)))
                .GroupBy(entry => entry.Key, entry => entry.Row)
                .ToDictionary(group => group.Key, group => group.ToArray());

            private readonly Dictionary<(int Slot, string Value), HistoryRow[]> byLiteral = rows
                .SelectMany(row => literalSlots.Select(slot => (Key: (slot, row.Evidence.Literals[slot]), Row: row)))
                .GroupBy(entry => entry.Key, entry => entry.Row)
                .ToDictionary(group => group.Key, group => group.ToArray());

            public IEnumerable<HistoryRow> Find(KeyEvidence material, KeyValuePair<int, Guid>[] stableReferences,
                KeyValuePair<int, string>[] stableLiterals)
            {
                var references = stableReferences.Where(pair => referenceSlots.Contains(pair.Key)).ToArray();
                var literals = stableLiterals.Where(pair => literalSlots.Contains(pair.Key)).ToArray();
                var candidates = references.Select(pair => (
                        Primary: byReference.GetValueOrDefault((pair.Key, pair.Value)) ?? [],
                        Original: byOriginal.GetValueOrDefault((pair.Key, material.OriginalReferenceAt(pair.Key),
                            !material.OriginalReferences.ContainsKey(pair.Key))) ?? []))
                    .Concat(literals.Select(pair => (Primary: byLiteral.GetValueOrDefault((pair.Key, pair.Value)) ?? [],
                        Original: Array.Empty<HistoryRow>())))
                    .Append((rows, [])).MinBy(group => group.Primary.Length + group.Original.Length);
                return candidates.Primary.Concat(candidates.Original).Where(row =>
                    references.All(pair => row.Evidence.References[pair.Key] == pair.Value
                        || material.SharesOneSidedOriginalReference(row.Evidence, pair.Key))
                    && literals.All(pair => row.Evidence.Literals[pair.Key] == pair.Value));
            }
        }

        private IEnumerable<(int Slot, string Name, Guid? Target)> ScopedNames(KeyEvidence evidence) =>
            evidence.Names().Select(name => (name.Slot, name.Name, schema?.NameTarget(name.Slot, evidence.MaterialTypeId)));

        private IEnumerable<QualityReferenceNameKey> ScopedReferences(KeyEvidence evidence) =>
            evidence.References.Where(pair => schema is null
                    || schema.MatchesAliasTarget(pair.Value, schema.NameTarget(pair.Key, evidence.MaterialTypeId)))
                .SelectMany(pair => targetsByReference[(pair.Key, pair.Value)]);

        private IReadOnlySet<int> StableTextSlots(KeyEvidence evidence)
        {
            var schemaSlots = StableSchemaTextSlots(evidence);
            // Подстановка имени не меняет роль артикула, подтверждённого снимком этой строки.
            var confirmed = evidence.Articles.Keys.Where(slot => evidence.Roles?.ConfirmsArticle(slot) == true);
            return evidence.Articles.Count == 0 ? schemaSlots : schemaSlots.Union(confirmed).ToHashSet();
        }

        private IReadOnlySet<int> StableSchemaTextSlots(KeyEvidence evidence)
        {
            if (schema is null) return NoStableTextSlots;
            if (evidence.MaterialTypeId is { } type && schema.Slots.TypedShapes.TryGetValue(type, out var declared))
            {
                if (!stableTextByType.TryGetValue(type, out var typedSlots))
                    stableTextByType[type] = typedSlots = declared.Where(pair =>
                        pair.Value is { Text: true, Unit: false, Reference: false }).Select(pair => pair.Key)
                        .Concat(schema.Slots.Text.Where(slot => !schema.Slots.Units.Contains(slot) && !declared.ContainsKey(slot)))
                        .ToHashSet();
                return typedSlots;
            }
            return StableSchemaFields(evidence, schema).Text;
        }

        private (HashSet<int> Text, HashSet<int> References) StableSchemaFields(KeyEvidence evidence, ReferenceEvidence schema)
        {
            var populated = schema.Slots.PopulatedPositions(evidence.SourceParts);
            // Учитываем UUID единиц и других ссылок, которые сохраняются при подстановке имени и возврате исходного UUID.
            var confirmed = ReadUuids(evidence.SourceParts).Where(pair => !evidence.OriginalReferences.ContainsKey(pair.Key)
                && !evidence.Articles.ContainsKey(pair.Key) && evidence.NameAt(pair.Key) is null
                && (evidence.Uuids is null || evidence.Uuids.GetValueOrDefault(pair.Key) == pair.Value));
            var confirmedTypes = schema.ObservedTypes(confirmed)
                .OrderBy(pair => pair.Key).ToDictionary();
            var shape = (string.Join(",", populated), string.Join(",", confirmedTypes.Select(pair => $"{pair.Key}:{pair.Value:D}")));
            if (!stableFieldsByShape.TryGetValue(shape, out var slots))
                stableFieldsByShape[shape] = slots = schema.Slots.StableFields(populated, confirmedTypes, schema.Types);
            return slots;
        }

        private IEnumerable<HistoryRow> FindByLiteral(KeyEvidence material) => hasHistoryLiterals || material.Literals.Count > 0
            ? material.CandidateTokens.SelectMany(token => byToken.Value
                .GetValueOrDefault((token, material.Signature.Required, material.Signature.References))?.Find(material, schema) ?? [])
            : [];

        private sealed class LiteralBucket(HistoryRow[] rows)
        {
            private readonly Dictionary<string, int> signatureOrder = rows.Select((row, index) => (row.Evidence.Signature.Literals, index))
                .DistinctBy(entry => entry.Literals).ToDictionary(entry => entry.Literals, entry => entry.index);
            private readonly CatalogLiterals[] catalogs = rows.Select((row, index) => (Row: row, Index: index))
                .GroupBy(entry => entry.Row.Evidence.CatalogTargetSignature)
                .Select(catalog => new CatalogLiterals(catalog.First().Row.Evidence.CatalogTargets,
                    catalog.GroupBy(entry => LiteralShape.Signature(entry.Row.Evidence))
                        .Select(group => new LiteralGroup(group.ToArray())).ToArray())).ToArray();

            public IEnumerable<HistoryRow> Find(KeyEvidence material, ReferenceEvidence? schema) => catalogs
                .Where(catalog => schema is null || schema.CompatibleCatalogTargets(material.CatalogTargets, catalog.Targets))
                .SelectMany(catalog => catalog.Groups).SelectMany(group => group.Find(material))
                .OrderBy(entry => signatureOrder[entry.Row.Evidence.Signature.Literals]).ThenBy(entry => entry.Index)
                .Select(entry => entry.Row);

            private sealed record CatalogLiterals(IReadOnlyDictionary<int, Guid> Targets, LiteralGroup[] Groups);
        }

        private sealed class LiteralShape(KeyEvidence evidence, IReadOnlySet<int>? slots = null)
        {
            private readonly HashSet<int> occupied = OccupiedSlots(evidence, slots).ToHashSet();
            private readonly HashSet<int> literals = LiteralSlots(evidence, slots).ToHashSet();

            // Строковый UUID совместим с таким же UUID или пустой позицией на другой стороне.
            public bool CanMatch(KeyEvidence material, IReadOnlySet<int>? stableSlots = null) =>
                !LiteralSlots(material, stableSlots).Any(slot => occupied.Contains(slot) && !literals.Contains(slot))
                && literals.All(slot => stableSlots?.Contains(slot) == false || material.Literals.ContainsKey(slot)
                    || string.IsNullOrEmpty(material.Parts.ElementAtOrDefault(slot)));

            public KeyValuePair<int, string>[] SharedLiterals(KeyEvidence material, IReadOnlySet<int>? stableSlots = null) =>
                material.Literals.Where(pair => literals.Contains(pair.Key) && stableSlots?.Contains(pair.Key) != false).ToArray();

            public static (string Occupied, string Literals) Signature(KeyEvidence evidence, IReadOnlySet<int>? slots = null) =>
                (string.Join(",", OccupiedSlots(evidence, slots).Order()), string.Join(",", LiteralSlots(evidence, slots).Order()));

            private static IEnumerable<int> OccupiedSlots(KeyEvidence evidence, IReadOnlySet<int>? slots) => slots is null
                ? Enumerable.Range(0, evidence.Parts.Length).Where(slot => !string.IsNullOrEmpty(evidence.Parts[slot]))
                    .Union(evidence.Literals.Keys)
                : slots.Where(slot => evidence.Literals.ContainsKey(slot) || !string.IsNullOrEmpty(evidence.Parts.ElementAtOrDefault(slot)));

            private static IEnumerable<int> LiteralSlots(KeyEvidence evidence, IReadOnlySet<int>? slots) =>
                slots is null ? evidence.Literals.Keys : evidence.Literals.Keys.Where(slots.Contains);
        }

        private sealed class LiteralGroup
        {
            private readonly LiteralShape shape;
            private readonly LiteralRows[] signatures;
            private readonly Dictionary<(int Slot, string Value), LiteralRows[]> byLiteral;

            public LiteralGroup((HistoryRow Row, int Index)[] rows)
            {
                shape = new LiteralShape(rows[0].Row.Evidence);
                signatures = rows.GroupBy(entry => entry.Row.Evidence.Signature.Literals)
                    .Select(group => new LiteralRows(group.Key, group.First().Row.Evidence.Literals, group.ToArray())).ToArray();
                byLiteral = signatures.SelectMany(group => group.Literals.Select(pair => (Position: (pair.Key, pair.Value), Group: group)))
                    .GroupBy(pair => pair.Position, pair => pair.Group).ToDictionary(group => group.Key, group => group.ToArray());
            }

            public IEnumerable<(HistoryRow Row, int Index)> Find(KeyEvidence material)
            {
                if (!shape.CanMatch(material)) return [];
                var required = shape.SharedLiterals(material);
                var candidates = signatures;
                foreach (var (slot, value) in required)
                {
                    if (!byLiteral.TryGetValue((slot, value), out var matching)) return [];
                    if (matching.Length < candidates.Length) candidates = matching;
                }
                return candidates.Where(group => group.Signature != material.Signature.Literals
                        && required.All(pair => group.Literals[pair.Key] == pair.Value))
                    .SelectMany(group => group.Rows);
            }

            private sealed record LiteralRows(string Signature, Dictionary<int, string> Literals, (HistoryRow Row, int Index)[] Rows);
        }

        private sealed class AliasBucket
        {
            private readonly ReferenceGroup[] groups;

            public AliasBucket(IEnumerable<HistoryRow> rows, Func<KeyEvidence, IReadOnlySet<int>> stableTextSlots)
            {
                groups = rows.Select((row, index) => (Row: row, Index: index, Slots: stableTextSlots(row.Evidence)))
                    .GroupBy(entry => (entry.Row.Evidence.ReferenceSlots, LiteralShape.Signature(entry.Row.Evidence, entry.Slots)))
                    .Select(group => new ReferenceGroup(group.Select(entry => (entry.Row, entry.Index)).ToArray(), group.First().Slots))
                    .ToArray();
            }

            public IEnumerable<HistoryRow> Find(KeyEvidence material, IReadOnlySet<int> stableTextSlots) =>
                groups.SelectMany(group => group.Find(material, stableTextSlots)).OrderBy(entry => entry.Index).Select(entry => entry.Row);
        }

        private sealed class ReferenceGroup
        {
            private readonly (HistoryRow Row, int Index)[] rows;
            private readonly HashSet<int> slots;
            private readonly LiteralShape literalShape;
            private readonly Dictionary<(int Slot, Guid Id), (HistoryRow Row, int Index)[]> byReference;
            private readonly Dictionary<(int Slot, string Value), (HistoryRow Row, int Index)[]> byLiteral;

            public ReferenceGroup((HistoryRow Row, int Index)[] rows, IReadOnlySet<int> stableTextSlots)
            {
                this.rows = rows;
                slots = rows[0].Row.Evidence.References.Keys.ToHashSet();
                literalShape = new LiteralShape(rows[0].Row.Evidence, stableTextSlots);
                byReference = rows.SelectMany(entry => entry.Row.Evidence.References
                        .Select(pair => (Reference: (pair.Key, pair.Value), Entry: entry)))
                    .GroupBy(pair => pair.Reference, pair => pair.Entry).ToDictionary(group => group.Key, group => group.ToArray());
                byLiteral = rows.SelectMany(entry => literalShape.SharedLiterals(entry.Row.Evidence)
                        .Select(pair => (Literal: (pair.Key, pair.Value), Entry: entry)))
                    .GroupBy(pair => pair.Literal, pair => pair.Entry).ToDictionary(group => group.Key, group => group.ToArray());
            }

            public IEnumerable<(HistoryRow Row, int Index)> Find(KeyEvidence material, IReadOnlySet<int> stableTextSlots)
            {
                // Учитываем строковый UUID заранее, когда его роль определена с обеих сторон.
                if (!literalShape.CanMatch(material, stableTextSlots)) return [];
                var references = material.References.Where(pair => slots.Contains(pair.Key)).ToArray();
                var literals = literalShape.SharedLiterals(material, stableTextSlots);
                // Выбираем наименьшую группу до просмотра строк, независимо от вида UUID.
                var candidates = references.Select(pair => byReference.GetValueOrDefault((pair.Key, pair.Value)) ?? [])
                    .Concat(literals.Select(pair => byLiteral.GetValueOrDefault((pair.Key, pair.Value)) ?? []))
                    .Append(rows).MinBy(group => group.Length)!;
                return candidates.Where(entry => references.All(pair => entry.Row.Evidence.References[pair.Key] == pair.Value)
                    && literals.All(pair => entry.Row.Evidence.Literals[pair.Key] == pair.Value));
            }
        }
    }
}
