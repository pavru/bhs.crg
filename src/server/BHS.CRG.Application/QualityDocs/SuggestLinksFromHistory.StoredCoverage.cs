namespace BHS.CRG.Application.QualityDocs;

public sealed partial class SuggestLinksFromHistoryHandler
{
    private static void ScoreStoredCoverage(HistoryProbe[] probes, HistoryRow[] history, ReferenceEvidence schema)
    {
        var spellings = new CompetingSpellingIndex(history, schema);
        var stored = probes.Where(probe => probe.Evidence.NameTargets.Count == 0 && !spellings.HasCompetitor(probe.Evidence)).ToArray();
        ScoreExactCoverage(stored, history, schema);
        var hasLiterals = history.Any(row => row.Evidence.Literals.Count > 0);
        var index = new Lazy<HistoryCandidateIndex>(() => new(history, NoAliases, schema));
        // Совместимые сохранённые ключи учитываем до чтения имён и независимо от наличия алиасов.
        foreach (var probe in stored)
            if ((hasLiterals || probe.Evidence.Literals.Count > 0)
                && (!probe.Best.IsComplete(probe.Evidence) || probe.Best.Order > 0))
                ScoreCompatibleCoverage(probe, index.Value, NoAliases, schema);
    }

    private static void ScoreExactCoverage(HistoryProbe[] probes, HistoryRow[] history, ReferenceEvidence schema)
    {
        var coverage = history.GroupBy(row => (row.Evidence.Signature, row.DocumentId,
                row.Evidence.ArticleSignature, row.Evidence.CatalogTargetSignature))
            .ToLookup(group => group.Key.Signature, group => new DocumentCoverage(group.First(),
                group.SelectMany(row => row.Evidence.Tokens.Select(token => (token, row.Order)))
                    .GroupBy(entry => entry.token).ToDictionary(entries => entries.Key, entries => entries.Min(entry => entry.Order))));
        foreach (var group in probes.GroupBy(probe => (probe.Evidence.Signature, probe.Evidence.CatalogTargetSignature)))
        {
            var targets = group.First().Evidence.CatalogTargets;
            var compatible = coverage[group.Key.Signature]
                .Where(match => schema.CompatibleCatalogTargets(targets, match.FirstRow.Evidence.CatalogTargets))
                .GroupBy(match => (match.FirstRow.DocumentId, match.FirstRow.Evidence.ArticleSignature));
            foreach (var matches in compatible)
            {
                var first = matches.First().FirstRow;
                var tokenOrder = matches.Count() == 1 ? matches.First().TokenOrder : matches.SelectMany(match => match.TokenOrder)
                    .GroupBy(pair => pair.Key).ToDictionary(entries => entries.Key, entries => entries.Min(pair => pair.Value));
                foreach (var probe in group)
                    ScoreContributingRows(probe, first, tokenOrder);
            }
        }
    }

    private static void ScoreContributingRows(HistoryProbe probe, HistoryRow first, Dictionary<string, int> tokenOrder)
    {
        var terms = probe.Evidence.Tokens;
        var articles = MatchedArticles(probe.Evidence, first.Evidence.Articles);
        var order = articles > 0 ? first.Order : int.MaxValue;
        var covered = 0;
        // Приоритет даёт только строка, которая покрывает слово или подтверждённый артикул.
        foreach (var term in terms)
        {
            if (!tokenOrder.TryGetValue(term, out var termOrder)) continue;
            order = Math.Min(order, termOrder);
            covered++;
        }
        probe.Best.Score(first.DocumentId, terms.Count, covered, articles, order);
    }

    private sealed record DocumentCoverage(HistoryRow FirstRow, Dictionary<string, int> TokenOrder);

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
            private readonly LiteralValueIndex<(HistoryRow Row, KeyValuePair<int, string>[] Literals)> byLiterals;
            private readonly int firstOrder;

            public LiteralRows((HistoryRow Row, KeyValuePair<int, string>[] Literals)[] entries)
            {
                firstOrder = entries[0].Row.Order;
                slots = entries[0].Literals.Select(pair => pair.Key).ToHashSet();
                byLiterals = new(entries, entry => entry.Literals);
            }

            public IEnumerable<HistoryRow> Find(KeyEvidence evidence, KeyValuePair<int, string>[] literals,
                ReferenceEvidence schema, int beforeOrder)
            {
                if (firstOrder >= beforeOrder) return [];
                var shared = literals.Where(pair => slots.Contains(pair.Key)).ToArray();
                var candidates = byLiterals.Find(shared);
                if (candidates.Length == 0 || candidates[0].Row.Order >= beforeOrder
                    || !schema.CompatibleCatalogTargets(evidence.CatalogTargets, candidates[0].Row.Evidence.CatalogTargets)) return [];
                return candidates.TakeWhile(entry => entry.Row.Order < beforeOrder).Select(entry => entry.Row);
            }
        }
    }

    private sealed class LiteralValueIndex<TRow>(TRow[] rows, Func<TRow, IEnumerable<KeyValuePair<int, string>>> readLiterals)
    {
        private readonly Dictionary<string, Dictionary<string, TRow[]>> bySharedSlots = [];

        public TRow[] Find(KeyValuePair<int, string>[] shared)
        {
            if (shared.Length == 0) return rows;
            // Пустая позиция не ограничивает поиск. Для заполненных проверяем сразу сочетание значений.
            var slots = string.Join(",", shared.Select(pair => pair.Key).Order());
            if (!bySharedSlots.TryGetValue(slots, out var byValues))
            {
                var positions = shared.Select(pair => pair.Key).ToHashSet();
                bySharedSlots[slots] = byValues = rows.GroupBy(row => KeyEvidence.LiteralSignature(
                        readLiterals(row).Where(pair => positions.Contains(pair.Key))))
                    .ToDictionary(group => group.Key, group => group.ToArray());
            }
            return byValues.GetValueOrDefault(KeyEvidence.LiteralSignature(shared)) ?? [];
        }
    }
}
