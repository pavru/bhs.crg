namespace BHS.CRG.Application.QualityDocs;

public sealed partial class SuggestLinksFromHistoryHandler
{
    internal sealed class HistoryCandidateIndex
    {
        private readonly IReadOnlyDictionary<(int Slot, Guid Id), IReadOnlySet<string>> names;
        private readonly bool hasHistoryLiterals;
        private readonly Lazy<Dictionary<(string Token, string Required, string References), LiteralBucket>> byToken;
        private readonly Dictionary<(int Slot, string Name, string Token), AliasBucket> byOldName;
        private readonly Dictionary<(int Slot, Guid Id, string Token), AliasBucket> byReference;
        private readonly ILookup<(int Slot, string Name), Guid> referencesByName;

        public HistoryCandidateIndex(HistoryRow[] history, IReadOnlyDictionary<(int Slot, Guid Id), IReadOnlySet<string>> names)
        {
            this.names = names;
            // Разные UUID в одной позиции исключаем до чтения строк. Подтверждённое имя
            // использует отдельный индекс и может уточнить схему и обязательные позиции ключа.
            hasHistoryLiterals = history.Any(row => row.Evidence.Literals.Count > 0);
            byToken = new(() => history.SelectMany(row => row.Evidence.Tokens.Select(token => (Token: token, Row: row)))
                .GroupBy(pair => (pair.Token, pair.Row.Evidence.Signature.Required, pair.Row.Evidence.Signature.References), pair => pair.Row)
                .ToDictionary(group => group.Key, group => new LiteralBucket(group.ToArray())));
            referencesByName = names.SelectMany(pair => pair.Value.Select(name => (Name: (pair.Key.Slot, name), pair.Key.Id)))
                .ToLookup(pair => pair.Name, pair => pair.Id);
            byOldName = history.SelectMany(row => row.Evidence.Names().Where(referencesByName.Contains)
                    .SelectMany(name => row.Evidence.TokensOutsideName(name.Slot).Select(token => (name.Slot, name.Name, token, row))))
                .GroupBy(pair => (pair.Slot, pair.Name, pair.token), pair => pair.row)
                .ToDictionary(group => group.Key, group => new AliasBucket(group));
            byReference = history.SelectMany(row => row.Evidence.References.Where(pair => names.ContainsKey((pair.Key, pair.Value)))
                    .SelectMany(reference => row.Evidence.TokensOutsideName(reference.Key)
                        .Select(token => (reference.Key, reference.Value, token, row))))
                .GroupBy(pair => (pair.Key, pair.Value, pair.token), pair => pair.row)
                .ToDictionary(group => group.Key, group => new AliasBucket(group));
        }

        public HistoryRow[] Find(KeyEvidence material)
        {
            var oldNames = material.References.Where(pair => names.ContainsKey((pair.Key, pair.Value)))
                .SelectMany(pair => names[(pair.Key, pair.Value)].SelectMany(name => material.TokensOutsideName(pair.Key)
                    .Select(token => (pair.Key, name, token))))
                .SelectMany(name => byOldName.GetValueOrDefault(name)?.Find(material.References) ?? []);
            var namedReferences = material.Names().SelectMany(name => referencesByName[name]
                    .SelectMany(id => material.TokensOutsideName(name.Slot).Select(token => (name.Slot, id, token))))
                .SelectMany(reference => byReference.GetValueOrDefault(reference)?.Find(material.References) ?? []);
            return FindByLiteral(material).Concat(oldNames).Concat(namedReferences).Distinct().ToArray();
        }

        private IEnumerable<HistoryRow> FindByLiteral(KeyEvidence material) => hasHistoryLiterals || material.Literals.Count > 0
            ? material.Tokens.SelectMany(token => byToken.Value
                .GetValueOrDefault((token, material.Signature.Required, material.Signature.References))?.Find(material) ?? [])
            : [];

        private sealed class LiteralBucket(HistoryRow[] rows)
        {
            private readonly Dictionary<string, int> signatureOrder = rows.Select((row, index) => (row.Evidence.Signature.Literals, index))
                .DistinctBy(entry => entry.Literals).ToDictionary(entry => entry.Literals, entry => entry.index);
            private readonly LiteralGroup[] groups = rows.Select((row, index) => (Row: row, Index: index))
                .GroupBy(entry => (Occupied: string.Join(",", OccupiedSlots(entry.Row.Evidence)),
                    Literals: string.Join(",", entry.Row.Evidence.Literals.Keys.Order())))
                .Select(group => new LiteralGroup(group.ToArray())).ToArray();

            public IEnumerable<HistoryRow> Find(KeyEvidence material) => groups.SelectMany(group => group.Find(material))
                .OrderBy(entry => signatureOrder[entry.Row.Evidence.Signature.Literals]).ThenBy(entry => entry.Index)
                .Select(entry => entry.Row);

            internal static IEnumerable<int> OccupiedSlots(KeyEvidence evidence) => Enumerable.Range(0, evidence.Parts.Length)
                .Where(slot => !string.IsNullOrEmpty(evidence.Parts[slot])).Union(evidence.Literals.Keys).Order();
        }

        private sealed class LiteralGroup
        {
            private readonly HashSet<int> occupied;
            private readonly HashSet<int> literalSlots;
            private readonly LiteralRows[] signatures;
            private readonly Dictionary<(int Slot, string Value), LiteralRows[]> byLiteral;

            public LiteralGroup((HistoryRow Row, int Index)[] rows)
            {
                occupied = LiteralBucket.OccupiedSlots(rows[0].Row.Evidence).ToHashSet();
                literalSlots = rows[0].Row.Evidence.Literals.Keys.ToHashSet();
                signatures = rows.GroupBy(entry => entry.Row.Evidence.Signature.Literals)
                    .Select(group => new LiteralRows(group.Key, group.First().Row.Evidence.Literals, group.ToArray())).ToArray();
                byLiteral = signatures.SelectMany(group => group.Literals.Select(pair => (Position: (pair.Key, pair.Value), Group: group)))
                    .GroupBy(pair => pair.Position, pair => pair.Group).ToDictionary(group => group.Key, group => group.ToArray());
            }

            public IEnumerable<(HistoryRow Row, int Index)> Find(KeyEvidence material)
            {
                // Строковый UUID совместим с таким же UUID или пустой позицией на другой стороне.
                if (material.Literals.Keys.Any(slot => occupied.Contains(slot) && !literalSlots.Contains(slot))) return [];
                var candidates = signatures;
                foreach (var slot in literalSlots)
                {
                    if (!material.Literals.TryGetValue(slot, out var value))
                    {
                        if (!string.IsNullOrEmpty(material.Parts.ElementAtOrDefault(slot))) return [];
                        continue;
                    }
                    if (!byLiteral.TryGetValue((slot, value), out var matching)) return [];
                    if (matching.Length < candidates.Length) candidates = matching;
                }
                return candidates.Where(group => group.Signature != material.Signature.Literals
                        && group.Literals.All(pair => !material.Literals.TryGetValue(pair.Key, out var value) || pair.Value == value))
                    .SelectMany(group => group.Rows);
            }

            private sealed record LiteralRows(string Signature, Dictionary<int, string> Literals, (HistoryRow Row, int Index)[] Rows);
        }

        private sealed class AliasBucket(IEnumerable<HistoryRow> rows)
        {
            private readonly ReferenceGroup[] groups = rows.Select((row, index) => (Row: row, Index: index))
                .GroupBy(entry => entry.Row.Evidence.ReferenceSlots).Select(group => new ReferenceGroup(group.ToArray())).ToArray();

            public IEnumerable<HistoryRow> Find(Dictionary<int, Guid> references) =>
                groups.SelectMany(group => group.Find(references)).OrderBy(entry => entry.Index).Select(entry => entry.Row);
        }

        private sealed class ReferenceGroup((HistoryRow Row, int Index)[] rows)
        {
            private readonly HashSet<int> slots = rows[0].Row.Evidence.References.Keys.ToHashSet();
            private readonly Dictionary<(int Slot, Guid Id), (HistoryRow Row, int Index)[]> byReference = rows
                .SelectMany(entry => entry.Row.Evidence.References.Select(pair => (Reference: (pair.Key, pair.Value), Entry: entry)))
                .GroupBy(pair => pair.Reference, pair => pair.Entry).ToDictionary(group => group.Key, group => group.ToArray());

            public IEnumerable<(HistoryRow Row, int Index)> Find(Dictionary<int, Guid> references)
            {
                // Внутри группы позиции ссылок одинаковы. Начинаем с наименьшей выборки по общему UUID.
                var candidates = rows;
                foreach (var (slot, id) in references)
                {
                    if (!slots.Contains(slot)) continue;
                    if (!byReference.TryGetValue((slot, id), out var matching)) return [];
                    if (matching.Length < candidates.Length) candidates = matching;
                }
                return candidates.Where(entry => references.All(pair =>
                    !entry.Row.Evidence.References.TryGetValue(pair.Key, out var id) || id == pair.Value));
            }
        }
    }
}
