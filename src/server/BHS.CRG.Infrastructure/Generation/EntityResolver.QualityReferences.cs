using System.Text.Json;
using BHS.CRG.Application.Generation;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Objects;
using BHS.CRG.Infrastructure.Common;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Infrastructure.Generation;

public partial class EntityResolver
{
    private async Task<(ResolvedEntryData Entry, Guid TypeId)> ReadCatalogEntryAsync(Guid id, ReferenceContext references,
        CancellationToken ct)
    {
        if (references.CatalogEntries.TryGetValue(id, out var entry)) return entry;

        // Кэшируем карточку до раскрытия вложенных ссылок. Глубина и допустимость ссылок на документ
        // по-прежнему зависят от местоположения каждого вхождения в контексте.
        var row = await db.DomainObjects.AsNoTracking().Where(o => o.Id == id)
            .Select(o => new { o.Data, o.CompositeTypeId }).FirstOrDefaultAsync(ct);
        entry = row is null ? default
            : (await ResolveEntryDataAsync(id, row.Data.RootElement, references.Scope, [id], ct), row.CompositeTypeId);
        references.CatalogEntries.Add(id, entry);
        return entry;
    }

    public async Task<IReadOnlyDictionary<Guid, QualityReferenceInfo>> ReadQualityReferencesAsync(Guid setId, Guid[] ids,
        IReadOnlyDictionary<Guid, DocumentType> types, CancellationToken ct)
    {
        var scope = await ScopeChains.LoadAsync(db, setId, ct);
        var rows = await db.DomainObjects.AsNoTracking().Where(row => ids.Contains(row.Id) && row.Facet == null)
            .Select(row => new { row.Id, row.CompositeTypeId, row.DisplayName, row.ScopeLevel, row.ScopeId,
                DataForName = string.IsNullOrWhiteSpace(row.DisplayName) ? row.Data : null }).ToListAsync(ct);
        var references = new ReferenceContext(scope, new(() => Task.FromResult(new Dictionary<Guid, DocumentType>(types))), null);
        var result = new Dictionary<Guid, QualityReferenceInfo>();
        foreach (var row in rows.Where(row => scope.Contains(row.ScopeLevel, row.ScopeId)))
        {
            var displayName = string.IsNullOrWhiteSpace(row.DisplayName) ? null : row.DisplayName;
            var nameInData = displayName is null && row.DataForName is { } data
                ? await ReadMaterialNameInDataAsync(row.Id, row.CompositeTypeId, data, references, types, ct) : null;
            result.Add(row.Id, new(row.CompositeTypeId, displayName, nameInData));
        }
        return result;
    }

    public async Task<IReadOnlyDictionary<Guid, Guid>> ReadQualityReferenceTypesAsync(Guid setId, Guid[] ids, CancellationToken ct)
    {
        var scope = await ScopeChains.LoadAsync(db, setId, ct);
        return await QualityReferenceRows(scope).Where(row => ids.Contains(row.Id))
            .Select(row => new { row.Id, row.CompositeTypeId })
            .ToDictionaryAsync(row => row.Id, row => row.CompositeTypeId, ct);
    }

    private IQueryable<DomainObject> QualityReferenceRows(ScopeChain scope) =>
        db.DomainObjects.AsNoTracking().Where(row => row.Facet == null
            && (row.ScopeLevel == CatalogScope.System
                || row.ScopeLevel == CatalogScope.Set && row.ScopeId == scope.SetId
                || row.ScopeLevel == CatalogScope.Section && row.ScopeId == scope.SectionId
                || row.ScopeLevel == CatalogScope.Construction && row.ScopeId == scope.ConstructionId));

    public async Task<IReadOnlyDictionary<QualityReferenceNameKey, IReadOnlySet<string>>> ReadUniqueQualityReferenceNamesAsync(Guid setId,
        IReadOnlyDictionary<QualityReferenceNameKey, Guid> referenceTypes,
        IReadOnlyDictionary<int, HashSet<Guid>> catalogTypes, IReadOnlyList<DocumentType> types, CancellationToken ct)
    {
        if (referenceTypes.Count == 0) return new Dictionary<QualityReferenceNameKey, IReadOnlySet<string>>();
        var byId = types.ToDictionary(type => type.Id);
        var slots = referenceTypes.Keys.Where(position => position.Target is null).Select(position => position.Slot).ToHashSet();
        var allowedBySlot = catalogTypes.Where(pair => slots.Contains(pair.Key))
            .ToDictionary(pair => pair.Key, pair => CatalogFamily(pair.Value, byId));
        var allowedByTarget = referenceTypes.Keys.Select(position => position.Target).OfType<Guid>().Distinct()
            .ToDictionary(target => target, target => CatalogFamily([target], byId));
        var fallback = referenceTypes.Where(pair => pair.Key.Target is null && !allowedBySlot.ContainsKey(pair.Key.Slot)).ToArray();
        var rootByType = fallback.Length == 0
            ? new Dictionary<Guid, Guid>() : types.ToDictionary(type => type.Id, type => ReferenceTypeRoot(type.Id, byId));
        var fallbackRoots = fallback
            .Select(pair => rootByType.GetValueOrDefault(pair.Value)).ToHashSet();
        var family = allowedBySlot.Values.Concat(allowedByTarget.Values).SelectMany(allowed => allowed)
            .Concat(rootByType.Where(pair => fallbackRoots.Contains(pair.Value)).Select(pair => pair.Key)).Distinct().ToArray();
        var (visible, readContext) = await ReadVisibleQualityNamesAsync(setId, family, byId, ct);
        var candidateIds = referenceTypes.Keys.Select(position => position.Id).ToHashSet();
        var knownNames = new Dictionary<Guid, string?>();
        var requestedNames = new HashSet<string>();
        foreach (var row in visible.Where(row => candidateIds.Contains(row.Id)))
        {
            var name = await ReadQualityNameAsync(row, readContext, byId, ct);
            knownNames.Add(row.Id, name);
            requestedNames.UnionWith(QualityNames(row, name).Where(value => value.Length > 0));
        }
        if (requestedNames.Count == 0) return new Dictionary<QualityReferenceNameKey, IReadOnlySet<string>>();
        var visibleNames = new List<(Guid Id, Guid CompositeTypeId, string Name)>();
        foreach (var row in visible)
        {
            if (!knownNames.TryGetValue(row.Id, out var name))
                name = await ReadQualityNameAsync(row, readContext, byId, ct);
            foreach (var normalized in QualityNames(row, name).Where(requestedNames.Contains).Distinct())
                visibleNames.Add((row.Id, row.CompositeTypeId, normalized));
        }
        return KeepUniqueReferenceNames(visibleNames, referenceTypes, allowedBySlot, allowedByTarget, rootByType);
    }

    public async Task<IReadOnlyDictionary<QualityCatalogName, QualityCatalogCard?>> ReadQualityCatalogNamesAsync(Guid setId,
        IReadOnlySet<QualityCatalogName> names, IReadOnlyDictionary<Guid, DocumentType> types, CancellationToken ct)
    {
        var targets = names.Select(name => name.Target).Distinct().ToArray();
        var targetsByType = types.Keys.Select(type => (Type: type, Targets: targets.Where(target =>
                DocumentTypeSchemaReader.IsSameOrDescendant(type, target, types)).ToArray()))
            .Where(entry => entry.Targets.Length > 0).ToDictionary(entry => entry.Type, entry => entry.Targets);
        var (visible, context) = await ReadVisibleQualityNamesAsync(setId, targetsByType.Keys.ToArray(), types, ct);
        var requestedNames = names.Select(name => name.Name).ToHashSet();
        var matches = new Dictionary<QualityCatalogName, QualityCatalogCard?>();
        foreach (var row in visible)
        {
            var label = await ReadQualityNameAsync(row, context, types, ct);
            foreach (var name in QualityNames(row, label).Where(requestedNames.Contains).Distinct())
            foreach (var target in targetsByType[row.CompositeTypeId])
            {
                var key = new QualityCatalogName(target, name);
                if (names.Contains(key) && !matches.TryAdd(key, new(row.Id, row.CompositeTypeId))) matches[key] = null;
            }
        }
        return matches;
    }

    private static HashSet<Guid> CatalogFamily(IEnumerable<Guid> targets, IReadOnlyDictionary<Guid, DocumentType> types) =>
        types.Keys.Where(type => targets.Any(target => DocumentTypeSchemaReader.IsSameOrDescendant(type, target, types))).ToHashSet();

    private async Task<(List<QualityNameRow> Rows, ReferenceContext Context)> ReadVisibleQualityNamesAsync(Guid setId,
        Guid[] family, IReadOnlyDictionary<Guid, DocumentType> types, CancellationToken ct)
    {
        var scope = await ScopeChains.LoadAsync(db, setId, ct);
        var context = new ReferenceContext(scope, new(() => Task.FromResult(new Dictionary<Guid, DocumentType>(types))), null);
        // Архивная карточка тоже могла дать прежнюю связь и учитывается при проверке тёзок.
        var rows = await QualityReferenceRows(scope).Where(row => family.Contains(row.CompositeTypeId))
            .Select(row => new QualityNameRow(row.Id, row.CompositeTypeId, row.DisplayName, row.Aliases,
                string.IsNullOrWhiteSpace(row.DisplayName) ? row.Data : null)).ToListAsync(ct);
        return (rows, context);
    }

    private sealed record QualityNameRow(Guid Id, Guid CompositeTypeId, string? DisplayName,
        List<string> Aliases, JsonDocument? DataForName);

    private Task<string?> ReadQualityNameAsync(QualityNameRow row, ReferenceContext context,
        IReadOnlyDictionary<Guid, DocumentType> types, CancellationToken ct) => row.DataForName is { } data
        ? ReadMaterialNameInDataAsync(row.Id, row.CompositeTypeId, data, context, types, ct) : Task.FromResult(row.DisplayName);

    private static IEnumerable<string> QualityNames(QualityNameRow row, string? name) =>
        row.Aliases.Select(MatchKeyNormalizer.Normalize).Append(MatchKeyNormalizer.Normalize(name));

    private static IReadOnlyDictionary<QualityReferenceNameKey, IReadOnlySet<string>> KeepUniqueReferenceNames(
        List<(Guid Id, Guid CompositeTypeId, string Name)> visibleNames,
        IReadOnlyDictionary<QualityReferenceNameKey, Guid> referenceTypes,
        IReadOnlyDictionary<int, HashSet<Guid>> allowedBySlot, IReadOnlyDictionary<Guid, HashSet<Guid>> allowedByTarget,
        IReadOnlyDictionary<Guid, Guid> rootByType)
    {
        var result = new Dictionary<QualityReferenceNameKey, IReadOnlySet<string>>();
        var byName = visibleNames.ToLookup(row => row.Name);
        var byCard = visibleNames.ToLookup(row => row.Id);
        foreach (var (position, typeId) in referenceTypes)
        {
            var allowed = position.Target is { } target ? allowedByTarget[target] : allowedBySlot.GetValueOrDefault(position.Slot);
            if (allowed is not null && !allowed.Contains(typeId)) continue;
            var root = rootByType.GetValueOrDefault(typeId);
            var unique = byCard[position.Id].Select(row => row.Name).Where(name => !byName[name].Any(row =>
                row.Id != position.Id && (allowed?.Contains(row.CompositeTypeId)
                    ?? rootByType[row.CompositeTypeId] == root))).ToHashSet();
            if (unique.Count > 0) result.Add(position, unique);
        }
        return result;
    }

    private static Guid ReferenceTypeRoot(Guid typeId, IReadOnlyDictionary<Guid, DocumentType> byId)
    {
        var visited = new HashSet<Guid> { typeId };
        while (byId.GetValueOrDefault(typeId)?.ParentId is { } parent && byId.ContainsKey(parent) && visited.Add(parent))
            typeId = parent;
        return typeId;
    }

    private async Task<string?> ReadMaterialNameInDataAsync(Guid id, Guid typeId, JsonDocument ownData,
        ReferenceContext references, IReadOnlyDictionary<Guid, DocumentType> types, CancellationToken ct)
    {
        const string nameField = "Наименование";
        var entry = await ResolveEntryDataAsync(id, ownData.RootElement, references.Scope, [id], ct);
        if (entry.InvalidCatalogId is not null || entry.Data.ValueKind != JsonValueKind.Object) return null;
        var data = entry.Data;

        var field = DocumentTypeSchemaReader.Field(typeId, nameField, types);
        if (field is { Computed: true } && !string.IsNullOrWhiteSpace(field.Expression))
        {
            data = await ResolveMaterialNameRefsAsync(data, references, nodeDepth: 1, ct);
            data = ComputedFieldResolver.ResolveObject(WithTypeId(data, typeId), typeId, types, expressionEvaluator, [], path: "");
        }
        if (!data.TryGetProperty(nameField, out var name)) return null;
        if (name.ValueKind == JsonValueKind.Object)
            name = await ResolveMaterialNameRefsAsync(name, references, nodeDepth: 2, ct);
        return name.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(name.GetString()) ? name.GetString() : null;
    }

    private async Task<JsonElement> ResolveMaterialNameRefsAsync(JsonElement data, ReferenceContext references,
        int nodeDepth, CancellationToken ct)
    {
        var resolved = await ResolveNode(data, references, refDepth: 1, nodeDepth, allowInstanceRefs: true, ct);
        return HasDepthLimitedReference(resolved)
            ? await ResolveNode(resolved, references, refDepth: 0, nodeDepth, allowInstanceRefs: true, ct) : resolved;
    }

    private static bool HasDepthLimitedReference(JsonElement data) => data.ValueKind switch
    {
        JsonValueKind.Object => data.TryGetProperty("$ref", out _)
            ? data.TryGetProperty(RefUnresolved.Key, out var reason) && reason.ValueKind == JsonValueKind.String
                && reason.GetString() == RefUnresolved.DepthLimit
            : data.EnumerateObject().Any(property => HasDepthLimitedReference(property.Value)),
        JsonValueKind.Array => data.EnumerateArray().Any(HasDepthLimitedReference),
        _ => false,
    };
}
