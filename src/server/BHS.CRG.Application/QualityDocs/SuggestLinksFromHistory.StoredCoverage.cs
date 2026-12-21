using System.Numerics;
using BHS.CRG.Application.Generation;

namespace BHS.CRG.Application.QualityDocs;

public sealed partial class SuggestLinksFromHistoryHandler
{
    private static void ScoreStoredCoverage(HistoryProbe[] probes, HistoryRow[] history, ReferenceEvidence schema)
    {
        var spellings = new CompetingSpellingIndex(history, schema);
        var stored = probes.Where(probe => probe.Evidence.NameTargets.Count == 0 && !spellings.HasCompetitor(probe.Evidence)).ToArray();
        ScoreExactCoverage(stored, new ExactCoverageIndex(history, schema));
        var hasLiterals = history.Any(row => row.Evidence.Literals.Count > 0);
        var index = new Lazy<HistoryCandidateIndex>(() => new(history, NoAliases, schema));
        // Совместимые сохранённые ключи учитываем до чтения имён и независимо от наличия алиасов.
        foreach (var probe in stored)
            if ((hasLiterals || probe.Evidence.Literals.Count > 0)
                && (!probe.Best.IsComplete(probe.Evidence) || probe.Best.Order > 0))
                ScoreCompatibleCoverage(probe, index.Value, NoAliases, schema);
    }

    private static void ScoreExactCoverage(HistoryProbe[] probes, ExactCoverageIndex exact)
    {
        foreach (var probe in probes)
            foreach (var match in exact.Find(probe.Evidence))
                ScoreContributingRows(probe, match);
    }

    private sealed class ExactCoverageIndex(HistoryRow[] history, ReferenceEvidence schema)
    {
        private readonly ILookup<(string Required, string References, string Literals), DocumentCoverage> coverage = history
            .GroupBy(row => (row.Evidence.Signature, row.DocumentId, row.Evidence.ArticleSignature, row.Evidence.CatalogTargetSignature))
            .ToLookup(group => group.Key.Signature, group => new DocumentCoverage(group.First(), group
                .SelectMany(row => row.Evidence.Tokens.Select(token => (token, row.Order)))
                .GroupBy(entry => entry.token).ToDictionary(entries => entries.Key, entries => entries.Min(entry => entry.Order))));
        private readonly Dictionary<((string Required, string References, string Literals) Signature, string Targets),
            DocumentCoverage[]> byTargets = [];

        public DocumentCoverage[] Find(KeyEvidence evidence)
        {
            var key = (evidence.Signature, evidence.CatalogTargetSignature);
            if (!byTargets.TryGetValue(key, out var matches))
                byTargets[key] = matches = coverage[evidence.Signature]
                    .Where(match => schema.CompatibleCatalogTargets(evidence.CatalogTargets, match.FirstRow.Evidence.CatalogTargets))
                    .GroupBy(match => (match.FirstRow.DocumentId, match.FirstRow.Evidence.ArticleSignature))
                    .Select(group => group.Count() == 1 ? group.First() : new DocumentCoverage(group.First().FirstRow,
                        group.SelectMany(match => match.TokenOrder).GroupBy(pair => pair.Key)
                            .ToDictionary(entries => entries.Key, entries => entries.Min(pair => pair.Value))))
                    .ToArray();
            return matches;
        }
    }

    private static void ScoreContributingRows(HistoryProbe probe, DocumentCoverage match,
        CoverageScore? compatible = null)
    {
        var (first, tokenOrder) = match;
        var terms = probe.Evidence.Tokens;
        var articles = MatchedArticles(probe.Evidence, first.Evidence.Articles);
        var order = compatible?.Order ?? int.MaxValue;
        if (articles > 0) order = Math.Min(order, first.Order);
        var covered = compatible?.Words ?? 0;
        // Приоритет даёт только строка, которая покрывает слово или подтверждённый артикул.
        foreach (var term in terms)
        {
            if (tokenOrder.TryGetValue(term, out var termOrder))
            {
                order = Math.Min(order, termOrder);
                covered++;
            }
        }
        probe.Best.Score(first.DocumentId, terms.Count, covered, articles, order);
    }

    private sealed record DocumentCoverage(HistoryRow FirstRow, Dictionary<string, int> TokenOrder);

    private static void ScoreCompatibleCoverage(HistoryProbe probe, HistoryCandidateIndex index,
        IReadOnlyDictionary<QualityReferenceNameKey, IReadOnlySet<string>> names, ReferenceEvidence schema,
        ExactCoverageIndex? exact = null)
    {
        var material = probe.Evidence;
        var coverage = new Dictionary<(Guid DocumentId, (string Required, string References, string Literals) Signature,
            string ArticleSignature, int Articles), CompatibleDocumentCoverage>();
        var resolvedCoverage = new Dictionary<(Guid DocumentId, string Literals, string ArticleSignature), CompatibleDocumentCoverage>();
        foreach (var (documentId, previous, order) in index.Find(material))
        {
            if (MatchEvidence(material, previous, names, schema) is not { } match) continue;
            var articles = MatchedArticles(match.Material, match.Previous.Articles);
            if (articles == 0 && !match.Material.Tokens.Overlaps(match.Previous.Tokens)) continue;
            var confirmed = ReplayedCatalogCards(previous, match.Previous);
            var group = (documentId, (match.Material.RequiredLiteralSignature,
                match.Material.Signature.References, match.Previous.Signature.Literals), match.Previous.ArticleSignature, articles);
            if (!coverage.TryGetValue(group, out var entry)) coverage[group] = entry = new(match.Material.Tokens, articles);
            entry.Add(confirmed, match.Previous.Tokens, order);

            if (exact is null || !SameCoverageKey(material, match.Material, match.ReplayedMaterial)) continue;
            // Пустые поля совместимы с запросом, а разные сохранённые значения дают раздельное покрытие.
            var resolvedGroup = (documentId, match.Previous.Signature.Literals, match.Previous.ArticleSignature);
            if (!resolvedCoverage.TryGetValue(resolvedGroup, out var resolved)) resolvedCoverage[resolvedGroup] = resolved = new(material.Tokens, articles);
            resolved.Add(confirmed, match.Previous.Tokens, order);
        }

        foreach (var (key, entry) in coverage)
            ScoreCompatibleGroup(probe.Best, key.DocumentId, entry);
        if (exact is null || resolvedCoverage.Count == 0) return;
        foreach (var direct in exact.Find(material))
            if (resolvedCoverage.Remove((direct.FirstRow.DocumentId, direct.FirstRow.Evidence.Signature.Literals,
                direct.FirstRow.Evidence.ArticleSignature), out var resolved))
                ScoreContributingRows(probe, direct, resolved.BestCoverage(direct.TokenOrder));

        // Строки, вернувшие UUID в разных полях, могут покрывать один ключ без прямого совпадения.
        foreach (var (key, resolved) in resolvedCoverage)
            ScoreCompatibleGroup(probe.Best, key.DocumentId, resolved);
    }

    private static void ScoreCompatibleGroup(BestMatch best, Guid documentId, CompatibleDocumentCoverage group)
    {
        var coverage = group.BestCoverage();
        best.Score(documentId, group.TermCount, coverage.Words, group.Articles, coverage.Order);
    }

    private static readonly IReadOnlyDictionary<int, Guid> NoReplayedCards = new Dictionary<int, Guid>();

    private static IReadOnlyDictionary<int, Guid> ReplayedCatalogCards(KeyEvidence previous, KeyEvidence matched)
    {
        if (previous.OriginalReferences.Count == 0 || previous.Uuids is not { } actual) return NoReplayedCards;
        // Карточка единицы исключена из References, но остаётся подтверждением при возврате исходного UUID.
        return previous.OriginalReferences.Where(pair => matched.ReferenceAt(pair.Key) == pair.Value)
            .ToDictionary(pair => pair.Key, pair => actual[pair.Key]);
    }

    internal sealed class CompatibleDocumentCoverage(HashSet<string> terms, int articles)
    {
        private readonly Dictionary<string, CoveragePart> byConfirmedCards = [];
        public int TermCount => terms.Count;
        public int Articles { get; } = articles;

        public void Add(IReadOnlyDictionary<int, Guid> confirmed, HashSet<string> covered, int order)
        {
            var key = confirmed.Count == 0 ? "" : KeyEvidence.ReferenceSignature(confirmed);
            if (!byConfirmedCards.TryGetValue(key, out var part)) part = new(confirmed, [], order);
            part.Covered.UnionWith(covered);
            byConfirmedCards[key] = part with { Order = Math.Min(part.Order, order) };
        }

        public CoverageScore BestCoverage(IReadOnlyDictionary<string, int>? direct = null)
        {
            // При прямом совпадении нужны только новые слова и приоритет совместимых строк.
            var uncovered = direct is null ? terms : terms.Where(term => !direct.ContainsKey(term)).ToHashSet();
            var parts = byConfirmedCards.Values.ToArray();
            if (parts.Length == 1)
                return new(uncovered.Count(parts[0].Covered.Contains), parts[0].Order);

            var best = new CoverageScore(0, int.MaxValue);
            FindBestCoverage(parts, uncovered, ref best);
            return best;
        }

        private static void FindBestCoverage(CoveragePart[] parts, HashSet<string> terms, ref CoverageScore best)
        {
            var earliest = int.MaxValue;
            var possible = new HashSet<string>();
            foreach (var part in parts)
            {
                earliest = Math.Min(earliest, part.Order);
                foreach (var word in part.Covered)
                    if (terms.Contains(word))
                        possible.Add(word);
            }
            if (!best.CanImprove(possible.Count, earliest)) return;

            var conflicts = parts.SelectMany(part => part.Confirmed).Distinct().GroupBy(pair => pair.Key, pair => pair.Value)
                .Where(field => field.Skip(1).Any()).ToArray();
            if (conflicts.Length == 0 || possible.Count == 0)
            {
                best = new(possible.Count, earliest);
                return;
            }

            if (conflicts.Length > 1 && TryScoreIndependentParts(parts, conflicts, possible, ref best))
                return;

            var limit = CoverageLimit(parts, conflicts, possible);
            if (!best.CanImprove(limit, earliest)) return;

            // Строка без подтверждённой карточки может дополнить каждую группу, но не склеивает разные карточки.
            var slot = conflicts[0].Key;
            var byCard = parts.ToLookup(part => part.Confirmed.TryGetValue(slot, out var card) ? (Guid?)card : null);
            var unknown = byCard[null];
            foreach (var card in byCard.Where(group => group.Key.HasValue).OrderBy(group => group.Min(part => part.Order)))
            {
                FindBestCoverage([.. card, .. unknown], terms, ref best);
                if (!best.CanImprove(limit, earliest)) return;
            }
        }

        private static bool TryScoreIndependentParts(CoveragePart[] parts, IGrouping<int, Guid>[] conflicts,
            HashSet<string> terms, ref CoverageScore best)
        {
            var slots = conflicts.Select(field => field.Key).ToHashSet();
            var covered = new HashSet<string>();
            var earliest = int.MaxValue;
            var alternatives = SeparateCompatibleParts(parts, slots, terms, covered, ref earliest);
            AddGuaranteedWords(alternatives, conflicts, slots, terms, covered);
            var remaining = covered.Count == 0 ? terms : terms.Except(covered).ToHashSet();
            var components = CoverageComponents(alternatives, slots, remaining);
            // Если разбиение оставило все строки в одной группе, ветвимся по карточкам.
            if (components.Length == 1 && alternatives.Length == parts.Length) return false;

            var words = covered.Count;
            // Между компонентами нет ни конфликтов карточек, ни общих непокрытых слов.
            foreach (var component in components)
            {
                var score = new CoverageScore(0, int.MaxValue);
                FindBestCoverage(component, remaining, ref score);
                words += score.Words;
                earliest = Math.Min(earliest, score.Order);
            }
            if (best.CanImprove(words, earliest)) best = new(words, earliest);
            return true;
        }

        private static CoveragePart[] SeparateCompatibleParts(CoveragePart[] parts, HashSet<int> slots,
            HashSet<string> terms, HashSet<string> covered, ref int earliest)
        {
            List<CoveragePart>? alternatives = null;
            for (var index = 0; index < parts.Length; index++)
            {
                var part = parts[index];
                if (HasConflict(part, slots))
                {
                    alternatives?.Add(part);
                    continue;
                }

                // Пока все строки конфликтуют, используем исходный массив.
                alternatives ??= [.. parts.AsSpan(0, index)];
                earliest = Math.Min(earliest, part.Order);
                foreach (var word in part.Covered)
                    if (terms.Contains(word))
                        covered.Add(word);
            }
            return alternatives?.ToArray() ?? parts;
        }

        private static bool HasConflict(CoveragePart part, HashSet<int> slots)
        {
            foreach (var slot in part.Confirmed.Keys)
                if (slots.Contains(slot))
                    return true;
            return false;
        }

        private static void AddGuaranteedWords(CoveragePart[] parts, IGrouping<int, Guid>[] conflicts,
            HashSet<int> slots, HashSet<string> terms, HashSet<string> covered)
        {
            var byCard = WordsBySingleConflict(parts, slots);
            var choices = new List<HashSet<string>>();
            foreach (var field in conflicts)
            {
                choices.Clear();
                foreach (var card in field)
                {
                    if (!byCard.TryGetValue(new(field.Key, card), out var words))
                    {
                        choices.Clear();
                        break;
                    }
                    choices.Add(words.Words);
                }

                // Достаточно проверить слова самой маленькой карточки. Копия всех слов запроса не нужна.
                if (choices.MinBy(words => words.Count) is not { } smallest) continue;
                foreach (var word in smallest)
                    if (terms.Contains(word) && !covered.Contains(word) && OnEveryCard(word, choices))
                        covered.Add(word);
            }
        }

        private static Dictionary<KeyValuePair<int, Guid>, (HashSet<string> Words, bool OwnsWords)> WordsBySingleConflict(
            CoveragePart[] parts, HashSet<int> slots)
        {
            var byCard = new Dictionary<KeyValuePair<int, Guid>, (HashSet<string> Words, bool OwnsWords)>();
            foreach (var part in parts)
            {
                if (SingleConflict(part, slots) is not { } card) continue;
                if (!byCard.TryGetValue(card, out var words))
                {
                    byCard.Add(card, (part.Covered, false));
                    continue;
                }

                if (!words.OwnsWords) byCard[card] = words = (new HashSet<string>(words.Words), true);
                words.Words.UnionWith(part.Covered);
            }
            return byCard;
        }

        private static KeyValuePair<int, Guid>? SingleConflict(CoveragePart part, HashSet<int> slots)
        {
            KeyValuePair<int, Guid>? card = null;
            foreach (var pair in part.Confirmed)
            {
                if (!slots.Contains(pair.Key)) continue;
                // Слово не должно зависеть от выбора карточки в другой конфликтующей позиции.
                if (card.HasValue) return null;
                card = pair;
            }
            return card;
        }

        private static bool OnEveryCard(string word, List<HashSet<string>> choices)
        {
            foreach (var words in choices)
                if (!words.Contains(word))
                    return false;
            return true;
        }

        private static CoveragePart[][] CoverageComponents(CoveragePart[] parts, HashSet<int> conflicts, HashSet<string> terms)
        {
            var parents = Enumerable.Range(0, parts.Length).ToArray();
            var bySlot = new Dictionary<int, int>();
            var byWord = new Dictionary<string, int>();
            var componentCount = parts.Length;
            for (var index = 0; index < parts.Length; index++)
            {
                foreach (var slot in parts[index].Confirmed.Keys)
                    if (conflicts.Contains(slot))
                        Connect(bySlot, slot, index);
                foreach (var word in parts[index].Covered)
                    if (terms.Contains(word))
                        Connect(byWord, word, index);
                if (componentCount == 1) return [parts];
            }
            return Enumerable.Range(0, parts.Length).GroupBy(Root, index => parts[index])
                .Select(group => group.ToArray()).ToArray();

            void Connect<TKey>(Dictionary<TKey, int> firstByKey, TKey key, int index) where TKey : notnull
            {
                if (firstByKey.TryAdd(key, index)) return;
                var current = Root(index);
                var first = Root(firstByKey[key]);
                if (current == first) return;
                parents[current] = first;
                componentCount--;
            }

            int Root(int index)
            {
                while (parents[index] != index)
                {
                    parents[index] = parents[parents[index]];
                    index = parents[index];
                }
                return index;
            }
        }

        private static int CoverageLimit(CoveragePart[] parts, IGrouping<int, Guid>[] conflicts, HashSet<string> uncounted)
        {
            var limit = 0;
            var unrestricted = new HashSet<string>();
            var constrained = new HashSet<string>();
            foreach (var field in conflicts)
            {
                var slot = field.Key;
                // Слова, которые в этой позиции дают только строки с карточкой,
                // можно получить не более чем от одной карточки. Каждое слово учитываем один раз.
                ReadWordsWithoutCard(parts, slot, uncounted, unrestricted);
                if (unrestricted.Count == uncounted.Count) continue;
                constrained.Clear();
                foreach (var word in uncounted)
                    if (!unrestricted.Contains(word))
                        constrained.Add(word);
                limit += parts.Where(part => part.Confirmed.ContainsKey(slot)).GroupBy(part => part.Confirmed[slot])
                    .Max(card => card.SelectMany(part => part.Covered).Where(constrained.Contains).Distinct().Count());
                uncounted.ExceptWith(constrained);
                if (uncounted.Count == 0) break;
            }
            return limit + uncounted.Count;
        }

        private static void ReadWordsWithoutCard(CoveragePart[] parts, int slot, HashSet<string> uncounted,
            HashSet<string> unrestricted)
        {
            unrestricted.Clear();
            foreach (var part in parts)
            {
                if (part.Confirmed.ContainsKey(slot)) continue;
                foreach (var word in part.Covered)
                    if (uncounted.Contains(word))
                        unrestricted.Add(word);
                if (unrestricted.Count == uncounted.Count) return;
            }
        }
    }

    internal readonly record struct CoverageScore(int Words, int Order)
    {
        public bool CanImprove(int words, int order) => words > Words || words == Words && order < Order;
    }

    private readonly record struct CoveragePart(IReadOnlyDictionary<int, Guid> Confirmed, HashSet<string> Covered, int Order);

    private static bool SameCoverageKey(KeyEvidence material, KeyEvidence matched, KeyEvidence replayed)
    {
        if (matched.RequiredLiteralSignature != material.RequiredLiteralSignature
            || matched.Signature.Literals != material.Signature.Literals
            || matched.ArticleSignature != material.ArticleSignature
            || !matched.Tokens.SetEquals(material.Tokens)) return false;
        if (matched.Signature.References == material.Signature.References) return true;
        // Учитываем только замену ссылок, подтверждённую при одностороннем возврате UUID.
        return matched.Signature.References == replayed.Signature.References
            && matched.References.All(pair => material.ReferenceAt(pair.Key) == pair.Value
                || material.OriginalReferences.TryGetValue(pair.Key, out var original) && original == pair.Value)
            && material.References.All(pair => matched.ReferenceAt(pair.Key) == pair.Value
                || material.OriginalReferences.TryGetValue(pair.Key, out var original) && matched.ReferenceAt(pair.Key) == original);
    }

    internal sealed class CompetingSpellingIndex(HistoryRow[] history, ReferenceEvidence schema)
    {
        // Разные написания могут обозначать разные карточки. Откладываем оценку, если другое
        // написание присутствует в строке, которая может дать покрытие сертификата.
        private readonly Lazy<ILookup<(string References, int Slot, string Token), SpellingRows>> spellings = new(() =>
            history.SelectMany(row => UnresolvedSpellings(row.Evidence, schema)
                    .Select(part => (part.Slot, part.Token, part.Raw, Row: row)))
                .GroupBy(part => (part.Row.Evidence.Signature.References, part.Slot, part.Token, part.Raw), part => part.Row)
                .ToLookup(group => (group.Key.References, group.Key.Slot, group.Key.Token),
                    group => new SpellingRows(group.Key.Raw, new FixedLiteralIndex(group, schema))));

        public bool HasCompetitor(KeyEvidence evidence)
        {
            var fixedLiterals = FixedLiterals(evidence, schema);
            return UnresolvedSpellings(evidence, schema)
                .Any(part => spellings.Value[(evidence.Signature.References, part.Slot, part.Token)]
                    .Any(group => group.Raw != part.Raw && group.Index.Find(evidence, fixedLiterals).Any()));
        }

        private static IEnumerable<(int Slot, string Token, string Raw)> UnresolvedSpellings(
            KeyEvidence evidence, ReferenceEvidence schema) => CatalogNameSlots(evidence, schema)
            .Where(part => evidence.References.ContainsKey(part.Slot))
            .SelectMany(part => MatchTokens(evidence).Distinct().Select(token => (part.Slot, token, evidence.SourceParts[part.Slot])));

        private sealed record SpellingRows(string Raw, FixedLiteralIndex Index);
    }

    private static KeyValuePair<int, string>[] FixedLiterals(KeyEvidence evidence, ReferenceEvidence schema) =>
        evidence.Literals.Where(pair => IsFixedLiteral(evidence, pair.Key, schema)).ToArray();

    private static bool IsFixedLiteral(KeyEvidence evidence, int slot, ReferenceEvidence schema) =>
        evidence.Roles?.ConfirmsArticle(slot) == true
        || schema.Slots.DeclaredField(slot, evidence.MaterialTypeId) is { Text: true, Unit: false, Reference: false }
        || schema.Slots.Text.Contains(slot) && !schema.Slots.Units.Contains(slot);

    private sealed class FixedLiteralIndex(IEnumerable<HistoryRow> history, ReferenceEvidence schema)
    {
        private readonly LiteralRows[] groups = history.Select(row => (Row: row, Literals: FixedLiterals(row.Evidence, schema)))
            .GroupBy(entry => (entry.Row.Evidence.CatalogTargetSignature, Slots: SlotSignature(entry.Literals)))
            .Select(group => new LiteralRows(group.ToArray())).ToArray();

        public IEnumerable<HistoryRow> Find(KeyEvidence evidence, KeyValuePair<int, string>[] literals,
            int beforeOrder = int.MaxValue) => groups.SelectMany(group => group.Find(evidence, literals, schema, beforeOrder));

        private static string SlotSignature(IEnumerable<KeyValuePair<int, string>> literals) =>
            string.Join(",", literals.Select(pair => pair.Key).Order());

        private sealed class LiteralRows
        {
            private readonly HashSet<int> slots;
            private readonly RowIndex<(HistoryRow Row, KeyValuePair<int, string>[] Literals)> rows;
            private readonly Dictionary<KeyValuePair<int, string>, Dictionary<int, ulong>> byLiterals;
            private readonly int firstOrder;

            public LiteralRows((HistoryRow Row, KeyValuePair<int, string>[] Literals)[] entries)
            {
                firstOrder = entries[0].Row.Order;
                slots = entries[0].Literals.Select(pair => pair.Key).ToHashSet();
                rows = new(entries);
                byLiterals = rows.Index(entry => entry.Literals);
            }

            public IEnumerable<HistoryRow> Find(KeyEvidence evidence, KeyValuePair<int, string>[] literals,
                ReferenceEvidence schema, int beforeOrder)
            {
                if (firstOrder >= beforeOrder) yield break;
                using var candidates = rows.Find(literals.Where(pair => slots.Contains(pair.Key))
                    .Select(pair => new RowFilter(byLiterals.GetValueOrDefault(pair)))).GetEnumerator();
                if (!candidates.MoveNext() || candidates.Current.Row.Order >= beforeOrder
                    || !schema.CompatibleCatalogTargets(evidence.CatalogTargets, candidates.Current.Row.Evidence.CatalogTargets)) yield break;
                do
                {
                    yield return candidates.Current.Row;
                } while (candidates.MoveNext() && candidates.Current.Row.Order < beforeOrder);
            }
        }
    }

    internal readonly record struct RowFilter(Dictionary<int, ulong>? Primary, Dictionary<int, ulong>? Alternative = null)
    {
        public int BlockCount => (Primary?.Count ?? 0) + (Alternative?.Count ?? 0);

        public IEnumerable<int> Blocks => (Primary?.Keys.AsEnumerable() ?? [])
            .Union(Alternative?.Keys.AsEnumerable() ?? []).Order();

        public ulong BitsAt(int block) => (Primary?.GetValueOrDefault(block) ?? 0) | (Alternative?.GetValueOrDefault(block) ?? 0);
    }

    internal sealed class RowIndex<TRow>(IReadOnlyList<TRow> rows)
    {
        private const int BlockSize = 64;

        public Dictionary<TKey, Dictionary<int, ulong>> Index<TKey>(Func<TRow, IEnumerable<TKey>> keys) where TKey : notnull
        {
            var entries = new Dictionary<TKey, Dictionary<int, ulong>>();
            for (var position = 0; position < rows.Count; position++)
            {
                var block = position / BlockSize;
                var bit = 1UL << (position % BlockSize);
                foreach (var key in keys(rows[position]))
                {
                    if (!entries.TryGetValue(key, out var blocks)) entries[key] = blocks = [];
                    blocks[block] = blocks.GetValueOrDefault(block) | bit;
                }
            }
            return entries;
        }

        public IEnumerable<TRow> Find(IEnumerable<RowFilter> filters)
        {
            var conditions = filters.ToArray();
            if (conditions.Length == 0) return rows;
            var smallest = conditions.MinBy(filter => filter.BlockCount);
            if (smallest.BlockCount == 0) return [];
            return MatchingRows(conditions, smallest);
        }

        private IEnumerable<TRow> MatchingRows(RowFilter[] conditions, RowFilter smallest)
        {
            // Каждый блок описывает до 64 строк. Сами строки читаются только после пересечения всех полей.
            foreach (var block in smallest.Blocks)
            {
                var bits = ulong.MaxValue;
                foreach (var filter in conditions)
                {
                    bits &= filter.BitsAt(block);
                    if (bits == 0) break;
                }
                while (bits != 0)
                {
                    yield return rows[block * BlockSize + BitOperations.TrailingZeroCount(bits)];
                    bits &= bits - 1;
                }
            }
        }
    }
}
