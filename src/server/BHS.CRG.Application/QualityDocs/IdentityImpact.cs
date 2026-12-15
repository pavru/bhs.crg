using System.Text.Json;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Objects;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.DataSets;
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
/// <param name="UnverifiedLinks">Сколько связок нужно сверить на данных привязанных наборов.</param>
public record IdentityImpact(
    bool Changed, IReadOnlyList<string> Before, IReadOnlyList<string> After, int AffectedLinks,
    int LostLinks = 0, int ConflictingLinks = 0, int UnverifiedLinks = 0);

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
    IScopeSubtree subtree,
    IEffectiveDataSetBindingReader bindingReader,
    IRepository<DataSetSource> sourceRepo,
    IDocumentReferenceSourceReader documentReader,
    IRepository<QualityDocument> qualityRepo,
    IRepository<PrimitiveType> primitiveRepo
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
        var beforeQualityField = MaterialIdentity.QualityDocFieldOf(types);
        var afterQualityField = MaterialIdentity.QualityDocFieldOf(proposed);
        var keyShapeChanged = !before.SequenceEqual(after) || beforeQualityField != afterQualityField;
        var schemaChanged = keyShapeChanged || beforeTypes.Count != afterTypes.Count
            || beforeTypes.Any(pair => !afterTypes.TryGetValue(pair.Key, out var fields)
                || !pair.Value.SequenceEqual(fields));
        var oldSchema = new MaterialKeySchema(types);
        var nextSchema = new MaterialKeySchema(proposed);
        var containers = oldSchema.MaterialContainers();
        var nextContainers = nextSchema.MaterialContainers();
        var oldProfiles = LevelProfiles.ResolveTypes(types);
        var nextProfiles = LevelProfiles.ResolveTypes(proposed);
        var materialPathsChanged = oldSchema.HasChangedMaterialPaths(nextSchema, containers, nextContainers);
        var globalBindingImpact = keyShapeChanged || !oldProfiles.SequenceEqual(nextProfiles);
        schemaChanged |= materialPathsChanged || globalBindingImpact;
        var untypedChanged = !oldSchema.SameUntypedReferenceFields(nextSchema);
        var untypedPathsChanged = oldSchema.HasChangedUntypedPaths(nextSchema);
        var bindingSets = globalBindingImpact ? [] : await MaterialBindingDependencies.ChangedDocumentSetsAsync(
            q.TypeId, types, proposed, before, beforeQualityField, oldSchema, nextSchema,
            materialPathsChanged || untypedPathsChanged || !oldSchema.SameReferenceMatching(nextSchema),
            bindingReader, sourceRepo, primitiveRepo, objectRepo, documentReader, subtree, ct);
        var scopes = new MaterialScopes(subtree, ct);
        if (!schemaChanged && !untypedChanged && !untypedPathsChanged && q.Changes is not { Count: > 0 })
        {
            if (bindingSets.Count == 0) return new(false, before, after, 0);
            var linksToCheck = await VisibleLinksAsync(bindingSets.Select(id => (Guid?)id), await linkRepo.GetAllAsync(ct), scopes);
            return new(true, before, after, linksToCheck.Count, UnverifiedLinks: linksToCheck.Count);
        }

        var replacements = (q.Changes ?? []).ToDictionary(change => change.RecordId, change => change.Data);
        containers.UnionWith(nextContainers);
        var ids = containers.ToArray();
        var documentTypes = types.Where(type => type.Kind == DocumentTypeKind.Document).Select(type => type.Id).ToHashSet();
        var rows = await objectRepo.FindAsync(row => ids.Contains(row.CompositeTypeId)
            || row.ScopeLevel == CatalogScope.Set && documentTypes.Contains(row.CompositeTypeId), ct);
        var objects = rows.ToDictionary(row => row.Id);
        var documentIds = rows.Where(row => row.ScopeLevel == CatalogScope.Set && documentTypes.Contains(row.CompositeTypeId))
            .Select(row => row.Id).ToArray();
        var profileTypeIds = oldProfiles.Concat(nextProfiles).Select(profile => profile.TypeId).OfType<Guid>().Distinct().ToArray();
        var profileRows = documentIds.Length == 0 || profileTypeIds.Length == 0 ? []
            : await objectRepo.FindAsync(row => profileTypeIds.Contains(row.CompositeTypeId) && row.ScopeId != null, ct);
        foreach (var row in profileRows) objects[row.Id] = row;
        var qualitySources = await MaterialDocumentFields.LoadSourcesAsync(objects, documentIds, replacements,
            objectRepo, documentReader, qualityRepo, ct);

        var setIds = rows.Where(row => row.ScopeLevel == CatalogScope.Set && documentTypes.Contains(row.CompositeTypeId))
            .Select(row => row.ScopeId).OfType<Guid>().ToHashSet();
        var oldLevelData = await ReadProfilesAsync(oldProfiles, profileRows, setIds, objects, null, scopes);
        var nextLevelData = await ReadProfilesAsync(nextProfiles, profileRows, setIds, objects, replacements, scopes);
        var candidates = new List<KeyChange>();
        foreach (var row in rows)
        {
            var scope = new MaterialScope(row.ScopeLevel, row.ScopeId);
            var document = scope.Level == CatalogScope.Set && scope.Id is not null && documentTypes.Contains(row.CompositeTypeId);
            var oldData = await EffectiveDataAsync(row, scope, objects, null, scopes);
            var nextData = await EffectiveDataAsync(row, scope, objects, replacements, scopes);
            if (document && scope.Id is { } setId)
            {
                var plugin = objects[row.Id].Facet?.PluginData.RootElement ?? default;
                oldData = MaterialDocumentFields.DocumentData(oldData, plugin, oldLevelData.GetValueOrDefault(setId));
                nextData = MaterialDocumentFields.DocumentData(nextData, plugin, nextLevelData.GetValueOrDefault(setId));
            }
            var old = await MaterialRowsAsync(oldData, row.CompositeTypeId, before, oldSchema, beforeQualityField, document,
                scope, scopes, objects, qualitySources, null);
            var next = await MaterialRowsAsync(nextData, row.CompositeTypeId, after, nextSchema, afterQualityField, document,
                scope, scopes, objects, qualitySources, replacements);
            foreach (var key in old.Keys.Union(next.Keys))
                candidates.Add(new(old.GetValueOrDefault(key, EmptyKeys), next.GetValueOrDefault(key, EmptyKeys), scope));
        }
        var changed = schemaChanged || untypedChanged || bindingSets.Count > 0 || candidates.Any(row => row.Before != row.After);
        if (!changed) return new(false, before, after, 0);
        var links = await linkRepo.GetAllAsync(ct);
        var unverified = links.Count == 0 ? [] : globalBindingImpact
            ? await UnverifiedLinksAsync(documentTypes, links, scopes, ct)
            : await VisibleLinksAsync(bindingSets.Select(id => (Guid?)id), links, scopes);
        var effects = await AssessAsync(links, candidates, keyShapeChanged, afterQualityField is not null, scopes, unverified);
        return new(true, before, after, effects.Affected, effects.Lost, effects.Conflicting, unverified.Count);
    }

    private async Task<HashSet<Guid>> UnverifiedLinksAsync(IReadOnlySet<Guid> documentTypes,
        IReadOnlyList<MaterialQualityLink> links, MaterialScopes scopes, CancellationToken ct)
    {
        // Реквизиты не содержат подставленных строк набора. Результат генерации зависит от входных
        // данных и прав на источники. Маппинг может передать ключ и в массив без типа материала,
        // поэтому владельцев ищем по самим привязкам, вне графа типизированных реквизитов.
        var bindings = await bindingReader.ReadAsync(ct);
        if (bindings.Count == 0) return [];
        var owners = bindings.Select(binding => binding.OwnerId).Distinct().ToArray();
        var documents = await objectRepo.FindAsync(row => owners.Contains(row.Id) && row.ScopeLevel == CatalogScope.Set
            && documentTypes.Contains(row.CompositeTypeId), ct);
        return await VisibleLinksAsync(documents.Select(row => row.ScopeId), links, scopes);
    }

    private static async Task<HashSet<Guid>> VisibleLinksAsync(IEnumerable<Guid?> sets,
        IReadOnlyList<MaterialQualityLink> links, MaterialScopes scopes)
    {
        var unverified = new HashSet<Guid>();
        foreach (var set in sets.Distinct())
            foreach (var link in links)
                if (await scopes.VisibleAsync(MaterialScope.Of(link), new(CatalogScope.Set, set)))
                    unverified.Add(link.Id);
        return unverified;
    }

    private static readonly MaterialMatchKeys EmptyKeys = new("", "");

    private static async Task<Dictionary<Guid, JsonElement>> ReadProfilesAsync(
        IReadOnlyList<(CatalogScope Level, string Key, Guid? TypeId)> selected, IReadOnlyList<DomainObject> profiles,
        IReadOnlySet<Guid> setIds, IReadOnlyDictionary<Guid, DomainObject> objects,
        IReadOnlyDictionary<Guid, JsonElement>? replacements, MaterialScopes scopes)
    {
        var byTypeAndLevel = profiles.ToLookup(row => (row.CompositeTypeId, row.ScopeLevel));
        var bySet = new Dictionary<Guid, Dictionary<string, JsonElement>>();
        foreach (var (level, key, typeId) in selected)
        {
            if (typeId is not { } id) continue;
            foreach (var profile in byTypeAndLevel[(id, level)])
                foreach (var setId in await scopes.SetsAsync(new(level, profile.ScopeId)))
                {
                    if (!setIds.Contains(setId)) continue;
                    if (!bySet.TryGetValue(setId, out var fields)) bySet[setId] = fields = [];
                    if (!fields.ContainsKey(key))
                        fields[key] = await EffectiveDataAsync(profile, new(CatalogScope.Set, setId), objects, replacements, scopes);
                }
        }
        return bySet.ToDictionary(pair => pair.Key, pair => JsonSerializer.SerializeToElement(pair.Value));
    }

    private static async Task<JsonElement> EffectiveDataAsync(DomainObject row, MaterialScope scope,
        IReadOnlyDictionary<Guid, DomainObject> objects, IReadOnlyDictionary<Guid, JsonElement>? replacements,
        MaterialScopes scopes)
    {
        var chain = new List<JsonElement>();
        var visited = new HashSet<Guid>();
        var current = row;
        while (visited.Add(current.Id))
        {
            var data = replacements?.GetValueOrDefault(current.Id, current.Data.RootElement) ?? current.Data.RootElement;
            chain.Add(data);
            if (BaseRefReader.GetBaseRefId(data) is not { } id || !objects.TryGetValue(id, out var parent)
                || !await scopes.VisibleAsync(new(parent.ScopeLevel, parent.ScopeId), scope)) break;
            current = parent;
        }
        chain.Reverse();
        return chain.Aggregate(BaseRefReader.MergeObjects);
    }

    private static async Task<Dictionary<string, MaterialMatchKeys>> MaterialRowsAsync(JsonElement data, Guid rootType,
        string[] fields, MaterialKeySchema schema, string? qualityField, bool document, MaterialScope scope, MaterialScopes scopes,
        IReadOnlyDictionary<Guid, DomainObject> objects, IReadOnlyDictionary<Guid, QualityDocument> qualitySources,
        IReadOnlyDictionary<Guid, JsonElement>? replacements)
    {
        var setId = scope.Level == CatalogScope.Set ? scope.Id : null;
        var rows = new Dictionary<string, MaterialMatchKeys>(StringComparer.Ordinal);
        await WalkAsync(data, rootType, "", -1, 0, allowInstances: true);
        return rows;

        async ValueTask WalkAsync(JsonElement value, Guid? declaredType, string path, int depth, int refDepth, bool allowInstances)
        {
            if (depth >= MaterialKeySchema.MaxDepth) return;
            (value, refDepth) = MaterialDocumentFields.ResolveFields(value, setId, objects, replacements, refDepth);
            if (allowInstances && refDepth < RefReader.MaxReferenceDepth && setId is not null
                && RefReader.TryDocumentInstance(value, out var instanceId) && await ResolveInstanceAsync(instanceId) is { } instance)
            {
                value = instance;
                refDepth++;
                allowInstances = false; // Генерация раскрывает целый документ только на один переход.
            }
            else if (refDepth < RefReader.MaxReferenceDepth && CatalogRefs.EntryId(value) is { } entryId
                && objects.TryGetValue(entryId, out var entry))
            {
                var effective = await EffectiveDataAsync(entry, scope, objects, replacements, scopes);
                value = MaterialDocumentFields.Stamp(effective, entry.CompositeTypeId);
                refDepth++;
            }
            if (value.ValueKind == JsonValueKind.Array)
            {
                var index = 0;
                foreach (var item in value.EnumerateArray())
                    await WalkAsync(item, declaredType, $"{path}/{index++}", depth + 1, refDepth, allowInstances);
                return;
            }
            if (value.ValueKind != JsonValueKind.Object || value.TryGetProperty("$ref", out _)) return;
            var type = schema.TypeOf(value, declaredType);
            // Генерация проверяет вложенные объекты реквизитов и при отсутствии тэга материала.
            var candidate = document ? depth >= 0 : type is { } id && schema.IsMaterial(id);
            if (candidate && (qualityField is null || !MaterialIdentity.HasQualityDoc(value, qualityField, ResolveQualityField)))
            {
                var keys = MaterialIdentity.MatchKeysOf(value, fields, schema.ReferenceFields(type), resolveValue: part =>
                    MaterialDocumentFields.ResolveFields(part, setId, objects, replacements, refDepth).Value);
                if (!IdentityKey.IsEmpty(keys.Current) || !IdentityKey.IsEmpty(keys.Legacy)) rows[path] = keys;
            }
            foreach (var property in value.EnumerateObject())
            {
                if (depth >= 0 && property.Name == qualityField) continue;
                var childType = document && depth < 0 ? schema.ContextFieldType(rootType, property.Name)
                    : schema.FieldType(type, property.Name);
                if (document || childType is not null)
                    await WalkAsync(property.Value, childType, $"{path}/{EscapePath(property.Name)}", depth + 1, refDepth, allowInstances);
            }

            JsonElement ResolveQualityField(JsonElement field)
            {
                var resolved = MaterialDocumentFields.ResolveFields(field, setId, objects, replacements, refDepth).Value;
                // Как в генерации, ссылка на отсутствующее поле остаётся указателем с диагностикой.
                return resolved.ValueKind == JsonValueKind.Undefined ? field : resolved;
            }
        }

        async ValueTask<JsonElement?> ResolveInstanceAsync(Guid id)
        {
            if (MaterialDocumentFields.ResolveInstance(id, setId, objects, replacements) is { } instance) return instance;
            if (!qualitySources.TryGetValue(id, out var doc) || doc.Scope != CatalogScope.System && doc.ScopeId is null
                || !await scopes.VisibleAsync(new(doc.Scope, doc.ScopeId), scope)) return null;
            return QualityDocShape.Build(doc.Requisites.RootElement, doc.DisplayName, doc.DocumentTypeId,
                doc.ScanBlobPath, doc.ScanFileName, doc.ScanMimeType);
        }
    }

    private static string EscapePath(string key) => key.Replace("~", "~0", StringComparison.Ordinal)
        .Replace("/", "~1", StringComparison.Ordinal);

    private static Dictionary<Guid, (string Key, (string? Type, Guid? Target) Shape)[]> MaterialTypes(
        IReadOnlyList<DocumentType> types)
    {
        var all = types.ToDictionary(type => type.Id);
        return types.Where(type => MaterialIdentity.IsMaterial(type, types)).ToDictionary(type => type.Id, type =>
        {
            var fields = DocumentTypeSchemaReader.EffectiveFields(type.Id, all).ToDictionary(field => field.Key);
            return SchemaTags.OrderedKeysWithTag(type, types, FunctionalTag.Identity)
                .Where(fields.ContainsKey).Select(key => (key, MaterialBindingDependencies.ShapeOf(fields[key]))).ToArray();
        });
    }

    private sealed record KeyChange(MaterialMatchKeys Before, MaterialMatchKeys After, MaterialScope Scope);
    private readonly record struct MaterialScope(CatalogScope Level, Guid? Id)
    {
        public static MaterialScope Of(MaterialQualityLink link) => new(link.Scope, link.ScopeId);
    }

    private static async Task<(int Affected, int Lost, int Conflicting)> AssessAsync(
        IReadOnlyList<MaterialQualityLink> links, IReadOnlyList<KeyChange> candidates, bool keyShapeChanged,
        bool hasQualityField, MaterialScopes scopes, IReadOnlySet<Guid> unverified)
    {
        if (!hasQualityField) return (links.Count, links.Count, 0);
        var oldKeys = links.ToDictionary(link => link.Id, link => IdentityKey.Canonicalize(link.MaterialKey));
        var oldLinks = links.OrderBy(link => link.Scope).ToLookup(link => oldKeys[link.Id]);
        var linkScopes = links.Select(MaterialScope.Of).Distinct().ToArray();
        var viewingScopes = new Dictionary<MaterialScope, IReadOnlyList<MaterialScope>>();
        var covered = new HashSet<Guid>();
        var expected = new HashSet<(MaterialQualityLink? Link, MaterialMatchKeys Keys, MaterialScope View)>();
        var destinations = new Dictionary<Guid, HashSet<string>>();
        var affected = new HashSet<Guid>();
        var lost = new HashSet<Guid>();
        var conflicting = new HashSet<Guid>();

        foreach (var row in candidates)
        {
            var matches = row.Before.InPriorityOrder().SelectMany(key => oldLinks[key]).OrderBy(link => link.Scope).ToArray();
            if (matches.Length == 0 && !row.After.InPriorityOrder().Any()) continue;
            if (!viewingScopes.TryGetValue(row.Scope, out var views))
            {
                var visible = new List<MaterialScope>();
                foreach (var scope in linkScopes.Append(row.Scope).Distinct())
                    if (await scopes.VisibleAsync(row.Scope, scope)) visible.Add(scope);
                viewingScopes[row.Scope] = views = visible;
            }
            foreach (var view in views)
            {
                MaterialQualityLink? winner = null;
                // Узкая область выигрывает, а внутри неё сначала проверяется точный ключ.
                foreach (var link in matches)
                {
                    if (!await scopes.VisibleAsync(MaterialScope.Of(link), view)) continue;
                    covered.Add(link.Id);
                    winner ??= link;
                }
                expected.Add((winner, row.After, view));
                if (winner is null) continue;
                var old = oldKeys[winner.Id];
                var key = row.After.InPriorityOrder().Contains(old) ? old : row.After.Current;
                if (IdentityKey.IsEmpty(key)) lost.Add(winner.Id);
                if (!destinations.TryGetValue(winner.Id, out var keys)) destinations[winner.Id] = keys = [];
                keys.Add(key);
            }
        }

        var moved = new List<(MaterialQualityLink Link, string Key)>();
        foreach (var link in links)
        {
            var old = oldKeys[link.Id];
            if (!destinations.TryGetValue(link.Id, out var keys))
            {
                if (keyShapeChanged && !covered.Contains(link.Id)) lost.Add(link.Id);
                moved.Add((link, old)); // связь пока существует, в том числе когда её перекрывает более узкая
                continue;
            }
            if (keys.Count > 1) conflicting.Add(link.Id);
            foreach (var key in keys.Where(key => !IdentityKey.IsEmpty(key)))
            {
                if (key != old) affected.Add(link.Id);
                moved.Add((link, key));
            }
        }

        foreach (var group in moved.GroupBy(row => (row.Link.Scope, row.Link.ScopeId, row.Key)))
            if (group.Select(row => row.Link.QualityDocumentId).Distinct().Skip(1).Any())
                conflicting.UnionWith(group.Select(row => row.Link.Id));
        var movedByKey = moved.OrderBy(row => row.Link.Scope).ToLookup(row => row.Key, row => row.Link);
        foreach (var (before, keys, view) in expected)
        {
            MaterialQualityLink? winner = null;
            foreach (var link in keys.InPriorityOrder().SelectMany(key => movedByKey[key]).OrderBy(link => link.Scope))
            {
                if (!await scopes.VisibleAsync(MaterialScope.Of(link), view)) continue;
                winner = link;
                break;
            }
            if (winner is null)
            {
                if (before is not null) lost.Add(before.Id);
            }
            else if (winner.QualityDocumentId != before?.QualityDocumentId)
            {
                if (before is not null) conflicting.Add(before.Id);
                conflicting.Add(winner.Id);
            }
        }
        affected.UnionWith(lost);
        affected.UnionWith(conflicting);
        affected.UnionWith(unverified);
        return (affected.Count, lost.Count, conflicting.Count);
    }

    private sealed class MaterialScopes(IScopeSubtree subtree, CancellationToken ct)
    {
        private readonly Dictionary<MaterialScope, IReadOnlyList<Guid>> sets = [];
        private readonly Dictionary<(MaterialScope, MaterialScope), bool> visibility = [];

        public async ValueTask<bool> VisibleAsync(MaterialScope source, MaterialScope view)
        {
            if (source.Level == CatalogScope.System) return true;
            if (source.Level < view.Level) return false;
            if (source.Level == view.Level) return source.Id == view.Id;
            if (!visibility.TryGetValue((source, view), out var result))
            {
                var inside = await SetsAsync(source);
                visibility[(source, view)] = result = (await SetsAsync(view)).Any(inside.Contains);
            }
            return result;
        }

        public async Task<IReadOnlyList<Guid>> SetsAsync(MaterialScope scope)
        {
            if (!sets.TryGetValue(scope, out var ids))
                sets[scope] = ids = await subtree.SetIdsUnderAsync(scope.Level, scope.Id, ct);
            return ids;
        }
    }
}
