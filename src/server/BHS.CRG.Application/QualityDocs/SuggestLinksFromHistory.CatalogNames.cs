using BHS.CRG.Application.Generation;

namespace BHS.CRG.Application.QualityDocs;

public sealed partial class SuggestLinksFromHistoryHandler
{
    private async Task<(HistoryProbe[] Probes, HistoryRow[] History, ReferenceEvidence Schema)> ResolveCatalogNamesAsync(
        Guid setId, HistoryProbe[] probes, HistoryRow[] history, ReferenceEvidence sourceSchema, CancellationToken ct)
    {
        var requested = history.Select(row => row.Evidence)
            .Concat(probes.Where(probe => !probe.Best.IsComplete(probe.Evidence)).Select(probe => probe.Evidence))
            .SelectMany(evidence => evidence.NameTargets.Select(pair => new QualityCatalogName(pair.Value, evidence.SourceParts[pair.Key])))
            .ToHashSet();
        var matches = await entities.ReadQualityCatalogNamesAsync(setId, requested, sourceSchema.Types, ct);
        var types = new Dictionary<Guid, Guid>(sourceSchema.ReferenceTypes);
        foreach (var card in matches.Values.OfType<QualityCatalogCard>()) types.TryAdd(card.Id, card.TypeId);
        var schema = sourceSchema with { ReferenceTypes = types };

        var resolvedProbes = new List<HistoryProbe>(probes.Length);
        foreach (var probe in probes)
            if (ResolveCatalogNameEvidence(probe.Evidence, matches, schema) is { } resolved)
                resolvedProbes.Add(probe with { Evidence = resolved });
        var resolvedHistory = new List<HistoryRow>(history.Length);
        foreach (var row in history)
            if (ResolveCatalogNameEvidence(row.Evidence, matches, schema) is { } resolved)
                resolvedHistory.Add(row with { Evidence = resolved });
        return (resolvedProbes.ToArray(), resolvedHistory.ToArray(), schema);
    }

    private static KeyEvidence? ResolveCatalogNameEvidence(KeyEvidence evidence,
        IReadOnlyDictionary<QualityCatalogName, QualityCatalogCard?> matches, ReferenceEvidence schema)
    {
        Dictionary<int, Guid>? resolved = null;
        foreach (var (slot, target) in evidence.NameTargets)
        {
            var raw = evidence.SourceParts[slot];
            if (!matches.TryGetValue(new(target, raw), out var card))
            {
                // UUID чужой карточки может быть прежним именем, если оно подтверждено в своей цели.
                if (Guid.TryParse(raw, out var id) && schema.IsForeignReference(id, target)) return null;
                continue;
            }
            if (card is null) return null;
            resolved ??= ReadUuids(evidence.SourceParts);
            resolved[slot] = card.Value.Id;
        }
        if (resolved is null) return evidence;
        var shapes = ShapesFor(evidence.SourceParts, resolved, schema, evidence.MaterialTypeId);
        return ReadEvidence(evidence.SourceParts, resolved, shapes, schema, evidence.Roles);
    }
}
