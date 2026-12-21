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
                    .Select(part => (part.Slot, part.Token, part.Raw, row.Evidence)))
                .GroupBy(part => (part.Evidence.Signature.References, part.Slot, part.Token, part.Raw), part => part.Evidence)
                .ToLookup(group => (group.Key.References, group.Key.Slot, group.Key.Token),
                    group => new SpellingRows(group.Key.Raw, group, schema)));

        public bool HasCompetitor(KeyEvidence evidence)
        {
            var fixedLiterals = FixedLiterals(evidence, schema);
            return UnresolvedSpellings(evidence, schema)
                .Any(part => spellings.Value[(evidence.Signature.References, part.Slot, part.Token)]
                    .Any(group => group.Raw != part.Raw && group.HasCompatibleRow(evidence, fixedLiterals, schema)));
        }

        private static IEnumerable<(int Slot, string Token, string Raw)> UnresolvedSpellings(
            KeyEvidence evidence, ReferenceEvidence schema) => CatalogNameSlots(evidence, schema)
            .Where(part => evidence.References.ContainsKey(part.Slot))
            .SelectMany(part => MatchTokens(evidence).Distinct().Select(token => (part.Slot, token, evidence.SourceParts[part.Slot])));

        private static KeyValuePair<int, string>[] FixedLiterals(KeyEvidence evidence, ReferenceEvidence schema) =>
            evidence.Literals.Where(pair => IsFixedLiteral(evidence, pair.Key, schema)).ToArray();

        private sealed class SpellingRows(string raw, IEnumerable<KeyEvidence> rows, ReferenceEvidence schema)
        {
            private readonly LiteralRows[] groups = rows.Select(row => (Row: row, Literals: FixedLiterals(row, schema)))
                .GroupBy(part => (part.Row.CatalogTargetSignature, Slots: string.Join(",", part.Literals.Select(pair => pair.Key).Order())))
                .Select(group => new LiteralRows(group.Select(part => part.Row).ToArray(),
                    group.First().Literals.Select(pair => pair.Key).ToHashSet())).ToArray();

            public string Raw { get; } = raw;

            public bool HasCompatibleRow(KeyEvidence evidence, KeyValuePair<int, string>[] literals, ReferenceEvidence schema) =>
                groups.Any(group => group.CanMatch(evidence, literals, schema));
        }

        private sealed class LiteralRows(KeyEvidence[] rows, HashSet<int> slots)
        {
            private readonly Dictionary<(int Slot, string Value), KeyEvidence[]> byValue = rows
                .SelectMany(row => slots.Select(slot => (Key: (slot, row.Literals[slot]), Row: row)))
                .GroupBy(part => part.Key, part => part.Row).ToDictionary(group => group.Key, group => group.ToArray());

            public bool CanMatch(KeyEvidence evidence, KeyValuePair<int, string>[] literals, ReferenceEvidence schema)
            {
                var shared = literals.Where(pair => slots.Contains(pair.Key)).ToArray();
                var candidates = shared.Select(pair => byValue.GetValueOrDefault((pair.Key, pair.Value)) ?? [])
                    .Append(rows).MinBy(group => group.Length)!;
                return candidates.Length > 0 && schema.CompatibleCatalogTargets(evidence.CatalogTargets, rows[0].CatalogTargets)
                    && candidates.Any(row => shared.All(pair => row.Literals[pair.Key] == pair.Value));
            }
        }
    }
}
