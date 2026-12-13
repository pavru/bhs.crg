using System.Text.Json;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Objects;
using BHS.CRG.Domain.Schema;
using Mediator;

namespace BHS.CRG.Application.QualityDocs;

/// <summary>
/// Что случится с картой привязок, если сохранить черновик схемы (issue #584).
/// </summary>
/// <param name="Changed">Меняются ли компоненты ключа или его значения.</param>
/// <param name="Before">Компоненты ключа сейчас — в порядке склейки.</param>
/// <param name="After">Компоненты ключа после сохранения — в порядке склейки.</param>
/// <param name="AffectedLinks">Сколько связок потребуется перенести или разобрать перед записью.</param>
/// <param name="LostLinks">Сколько связок не удалось однозначно восстановить из известных карточек.</param>
/// <param name="ConflictingLinks">Сколько связок участвуют в коллизии или разделении ключа.</param>
public record IdentityImpact(
    bool Changed, IReadOnlyList<string> Before, IReadOnlyList<string> After, int AffectedLinks,
    int LostLinks = 0, int ConflictingLinks = 0);

/// <summary>Итоговые данные карточки в предварительном плане перехода.</summary>
public sealed record MaterialIdentityChange(Guid RecordId, JsonElement Data);

/// <summary>
/// Предпросчёт последствий правки схемы и итоговых значений карточек. Считается тем же ключом,
/// который используется при подстановке сертификата в генерации.
/// </summary>
public record IdentityImpactQuery(Guid TypeId, JsonDocument DraftSchema,
    IReadOnlyList<MaterialIdentityChange>? Changes = null) : IRequest<IdentityImpact>;

public class IdentityImpactHandler(
    IRepository<DocumentType> typeRepo,
    IRepository<MaterialQualityLink> linkRepo,
    IRepository<DomainObject> objectRepo,
    IScopeSubtree subtree
) : IRequestHandler<IdentityImpactQuery, IdentityImpact>
{
    public async ValueTask<IdentityImpact> Handle(IdentityImpactQuery q, CancellationToken ct)
    {
        var types = await typeRepo.GetAllAsync(ct);
        var proposed = types.Select(t => t.Id == q.TypeId ? t.WithSchema(q.DraftSchema) : t).ToArray();
        var before = MaterialIdentity.KeysOf(types);
        var after = MaterialIdentity.KeysOf(proposed);
        var beforeTypes = MaterialTypes(types);
        var afterTypes = MaterialTypes(proposed);
        var beforeReferences = MaterialIdentity.ReferenceFieldsOf(types);
        var afterReferences = MaterialIdentity.ReferenceFieldsOf(proposed);
        var afterQualityField = MaterialIdentity.QualityDocFieldOf(proposed);
        var schemaChanged = !before.SequenceEqual(after) || beforeTypes.Count != afterTypes.Count
            || MaterialIdentity.QualityDocFieldOf(types) != afterQualityField
            || beforeTypes.Any(pair => !afterTypes.TryGetValue(pair.Key, out var fields)
                || !pair.Value.SequenceEqual(fields));
        if (!schemaChanged && q.Changes is not { Count: > 0 }) return new(false, before, after, 0);

        var replacements = (q.Changes ?? []).ToDictionary(change => change.RecordId, change => change.Data);
        var ids = beforeTypes.Keys.Concat(afterTypes.Keys).Distinct().ToArray();
        var rows = await objectRepo.FindAsync(row => row.Facet == null && ids.Contains(row.CompositeTypeId), ct);
        var candidates = rows.Select(row =>
        {
            var old = beforeTypes.ContainsKey(row.CompositeTypeId)
                ? MaterialIdentity.KeyOf(row.Data.RootElement, before, beforeReferences.GetValueOrDefault(row.CompositeTypeId)) : "";
            var next = afterTypes.ContainsKey(row.CompositeTypeId)
                ? MaterialIdentity.KeyOf(replacements.GetValueOrDefault(row.Id, row.Data.RootElement), after,
                    afterReferences.GetValueOrDefault(row.CompositeTypeId)) : "";
            return new KeyChange(old, next, row.ScopeLevel, row.ScopeId);
        }).ToArray();
        var links = await linkRepo.GetAllAsync(ct);
        var effects = await AssessAsync(links, candidates, schemaChanged, afterQualityField is not null, ct);
        return new(schemaChanged || candidates.Any(row => row.Before != row.After), before, after,
            effects.Affected, effects.Lost, effects.Conflicting);
    }

    private static Dictionary<Guid, (string Key, string Type, Guid? Target)[]> MaterialTypes(
        IReadOnlyList<DocumentType> types)
    {
        var all = types.ToDictionary(type => type.Id);
        return types.Where(type => MaterialIdentity.IsMaterial(type, types)).ToDictionary(type => type.Id, type =>
        {
            var fields = DocumentTypeSchemaReader.EffectiveFields(type.Id, all).ToDictionary(field => field.Key);
            return SchemaTags.OrderedKeysWithTag(type, types, FunctionalTag.Identity)
                .Where(fields.ContainsKey).Select(key => (key, fields[key].Type, fields[key].TypeId)).ToArray();
        });
    }

    private sealed record KeyChange(string Before, string After, CatalogScope Scope, Guid? ScopeId);

    private async Task<(int Affected, int Lost, int Conflicting)> AssessAsync(
        IReadOnlyList<MaterialQualityLink> links, KeyChange[] candidates, bool schemaChanged,
        bool hasQualityField, CancellationToken ct)
    {
        var byOldKey = candidates.Where(row => !IdentityKey.IsEmpty(row.Before)).ToLookup(row => row.Before);
        var oldLinks = links.ToLookup(link => IdentityKey.Canonicalize(link.MaterialKey));
        var moved = new List<(MaterialQualityLink Link, string Old, string Key)>();
        var affected = new HashSet<Guid>();
        var lost = new HashSet<Guid>();
        var conflicting = new HashSet<Guid>();
        var setCache = new Dictionary<(CatalogScope, Guid?), IReadOnlyList<Guid>>();

        async Task<IReadOnlyList<Guid>> SetsAsync(CatalogScope scope, Guid? id)
        {
            if (!setCache.TryGetValue((scope, id), out var sets))
                setCache[(scope, id)] = sets = await subtree.SetIdsUnderAsync(scope, id, ct);
            return sets;
        }

        async Task<bool> OverlapsAsync(CatalogScope first, Guid? firstId, CatalogScope second, Guid? secondId)
        {
            if (first == CatalogScope.System || second == CatalogScope.System) return true;
            if (first == second) return firstId == secondId;
            var sets = await SetsAsync(first, firstId);
            return (await SetsAsync(second, secondId)).Any(sets.Contains);
        }

        Task<bool> VisibleFromAsync(MaterialQualityLink link, CatalogScope scope, Guid? scopeId) =>
            link.Scope < scope ? Task.FromResult(false) : OverlapsAsync(link.Scope, link.ScopeId, scope, scopeId);

        foreach (var link in links)
        {
            var old = IdentityKey.Canonicalize(link.MaterialKey);
            var keys = new HashSet<string>();
            foreach (var row in byOldKey[old])
                if (await OverlapsAsync(row.Scope, row.ScopeId, link.Scope, link.ScopeId))
                    keys.Add(row.After);
            if (!hasQualityField || keys.Count == 0 && schemaChanged || keys.Any(IdentityKey.IsEmpty))
                lost.Add(link.Id);
            if (keys.Count > 1) conflicting.Add(link.Id);
            if (keys.Count == 0 && hasQualityField && !schemaChanged) keys.Add(old);
            foreach (var key in keys.Where(key => !IdentityKey.IsEmpty(key)))
            {
                if (key != old) affected.Add(link.Id);
                moved.Add((link, old, key));
            }
        }

        foreach (var group in moved.GroupBy(row => (row.Link.Scope, row.Link.ScopeId, row.Key)))
            if (group.Select(row => row.Link.QualityDocumentId).Distinct().Skip(1).Any())
                conflicting.UnionWith(group.Select(row => row.Link.Id));
        foreach (var group in moved.GroupBy(row => row.Key).Where(group =>
                     group.Select(row => row.Old).Distinct().Skip(1).Any()
                     && group.Select(row => row.Link.QualityDocumentId).Distinct().Skip(1).Any()))
        {
            foreach (var (scope, scopeId) in group.Select(row => (row.Link.Scope, row.Link.ScopeId)).Distinct())
            {
                var visible = new List<(MaterialQualityLink Link, string Old, string Key)>();
                foreach (var row in group)
                    if (await VisibleFromAsync(row.Link, scope, scopeId)) visible.Add(row);
                var winner = visible.MinBy(row => row.Link.Scope).Link;
                foreach (var old in visible.Select(row => row.Old).Distinct())
                {
                    foreach (var previous in oldLinks[old].OrderBy(link => link.Scope))
                    {
                        if (!await VisibleFromAsync(previous, scope, scopeId)) continue;
                        if (previous.QualityDocumentId != winner.QualityDocumentId)
                        {
                            conflicting.Add(previous.Id);
                            conflicting.Add(winner.Id);
                        }
                        break;
                    }
                }
            }
        }
        affected.UnionWith(lost);
        affected.UnionWith(conflicting);
        return (affected.Count, lost.Count, conflicting.Count);
    }
}
