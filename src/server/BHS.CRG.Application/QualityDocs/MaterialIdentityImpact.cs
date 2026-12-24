using System.Text.Json;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Generation;
using BHS.CRG.Application.Objects;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.DataSets;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Objects;
using BHS.CRG.Domain.Schema;
using Mediator;

namespace BHS.CRG.Application.QualityDocs;

/// <summary>Итоговые данные карточки в предварительном плане перехода.</summary>
public sealed record MaterialIdentityChange(Guid RecordId, JsonElement Data);

public sealed record MaterialIdentityImpact(
    bool Changed, IReadOnlyList<string> Before, IReadOnlyList<string> After, int AffectedLinks,
    int LostLinks = 0, int ConflictingLinks = 0, int UnverifiedLinks = 0);

/// <summary>Внутренний предпросчёт ключей и связей по сохранённым реквизитам и черновику правок.</summary>
public sealed record MaterialIdentityImpactQuery(Guid TypeId, JsonDocument DraftSchema,
    IReadOnlyList<MaterialIdentityChange>? Changes = null) : IRequest<MaterialIdentityImpact>;

public sealed class MaterialIdentityImpactHandler(
    IRepository<DocumentType> typeRepo,
    IRepository<MaterialQualityLink> linkRepo,
    IDocumentReferenceSourceReader sourceReader,
    IRepository<DocumentSet> sets,
    IRepository<Section> sections,
    IEffectiveDataSetBindingReader bindingReader,
    IRepository<DomainObject> objectRepo,
    IRepository<QualityDocument> qualityRepo,
    IRepository<DataSetSource> sourceRepo,
    IRepository<PrimitiveType> primitiveRepo
) : IRequestHandler<MaterialIdentityImpactQuery, MaterialIdentityImpact>
{
    public async ValueTask<MaterialIdentityImpact> Handle(MaterialIdentityImpactQuery query, CancellationToken ct)
    {
        var types = await typeRepo.GetAllAsync(ct);
        var proposed = types.Select(type => type.Id == query.TypeId ? type.WithSchema(query.DraftSchema) : type).ToArray();
        var before = ReadShape(types);
        var after = ReadShape(proposed);
        var beforeProfiles = LevelProfiles.ResolveTypes(types);
        var afterProfiles = LevelProfiles.ResolveTypes(proposed);
        var profilesChanged = !beforeProfiles.SequenceEqual(afterProfiles);
        var keyShapeChanged = !before.Fields.SequenceEqual(after.Fields) || before.QualityField != after.QualityField;
        var materialPathsChanged = before.Schema.HasChangedMaterialPaths(after.Schema, before.Containers, after.Containers);
        var schemaChanged = keyShapeChanged || profilesChanged || HasChangedMaterialTypes(types, proposed)
            || materialPathsChanged;
        var untypedFieldsChanged = !before.Schema.SameUntypedReferenceFields(after.Schema);
        var untypedPathsChanged = before.Schema.HasChangedUntypedPaths(after.Schema);
        var globalBindingImpact = keyShapeChanged || profilesChanged;
        var scopes = new MaterialScopes(sets, sections, ct);
        var profileTypes = beforeProfiles.Concat(afterProfiles).Select(profile => profile.TypeId).OfType<Guid>().Distinct().ToArray();
        IReadOnlyList<DomainObject>? loadedProfiles = null;
        var replacements = (query.Changes ?? []).ToDictionary(change => change.RecordId, change => change.Data);
        var sources = new MaterialDocumentFields.Sources(replacements, objectRepo, sourceReader, qualityRepo);
        var bindingSets = globalBindingImpact ? [] : await MaterialBindingDependencies.ChangedDocumentSetsAsync(
            query.TypeId, types, proposed, before.Fields, before.QualityField, before.Schema, after.Schema,
            materialPathsChanged || untypedPathsChanged || !before.Schema.SameReferenceMatching(after.Schema),
            replacements, sources, bindingReader, sourceReader, sourceRepo, primitiveRepo,
            setId => scopes.AncestorsAsync(new(CatalogScope.Set, setId)), ReadSetsWithProfilesAsync, ct);
        if (!schemaChanged && !untypedFieldsChanged && !untypedPathsChanged && query.Changes is not { Count: > 0 }
            && !HasChangedDocumentKeyAliases(query.TypeId, before, after))
        {
            if (bindingSets.Count == 0) return new(false, before.Fields, after.Fields, 0);
            var visibleLinks = await VisibleLinksAsync(bindingSets, await linkRepo.GetAllAsync(ct), scopes);
            return new(true, before.Fields, after.Fields, visibleLinks.Count, UnverifiedLinks: visibleLinks.Count);
        }

        var containers = before.Containers.Union(after.Containers).ToArray();
        var rows = await sourceReader.ReadIdentityImpactSourcesAsync(containers, ct);
        var profileRows = profileTypes.Length == 0 || !rows.Any(row => row.IsDocument) ? [] : await ReadProfilesAsync();
        var profiles = profileRows.ToLookup(row => (row.ScopeLevel, row.ScopeId, row.CompositeTypeId));
        await sources.LoadInitialAsync(rows.Concat(profileRows), ct);
        var savedFields = new MaterialDocumentFields(sources, draft: false);
        var draftFields = new MaterialDocumentFields(sources, draft: true);
        var catalogMarker = RefProvenance.NewQualityReferenceKey();
        var profileData = new Dictionary<MaterialScope, (JsonElement Before, JsonElement After)>();
        var candidates = new List<KeyChange>();
        do
        {
            profileData.Clear();
            candidates.Clear();
            foreach (var row in rows)
            {
                var scope = new MaterialScope(row.ScopeLevel, row.ScopeId);
                var ancestry = await scopes.AncestorsAsync(scope);
                (JsonElement Before, JsonElement After) levels = default;
                if (row.IsDocument && !profileData.TryGetValue(scope, out levels))
                    profileData[scope] = levels = (savedFields.Profiles(ancestry, beforeProfiles, profiles),
                        draftFields.Profiles(ancestry, afterProfiles, profiles));
                var old = ReadMaterialRows(row, before, after, savedFields, ancestry, levels.Before, catalogMarker);
                var next = ReadMaterialRows(row, after, before, draftFields, ancestry, levels.After, catalogMarker, old);
                candidates.AddRange(old.ChangesTo(next, scope));
            }
        }
        // Ссылки могут появиться после наложения базы, реквизитов и плагина.
        while (await sources.LoadMissingAsync(ct));
        if (!schemaChanged && !untypedFieldsChanged && bindingSets.Count == 0 && !candidates.Any(row => row.Before != row.After))
            return new(false, before.Fields, after.Fields, 0);

        var links = await linkRepo.GetAllAsync(ct);
        var unverified = links.Count == 0 ? [] : globalBindingImpact
            ? await UnverifiedLinksAsync(rows, links, scopes, ct)
            : await VisibleLinksAsync(bindingSets, links, scopes);
        var effects = await AssessAsync(links, candidates, keyShapeChanged, after.QualityField is not null, scopes, unverified);
        return new(true, before.Fields, after.Fields, effects.Affected, effects.Lost, effects.Conflicting, unverified.Count);

        async Task<IReadOnlyList<DomainObject>> ReadProfilesAsync()
        {
            if (loadedProfiles is not null) return loadedProfiles;
            return loadedProfiles = profileTypes.Length == 0 ? []
                : await objectRepo.FindAsync(row => profileTypes.Contains(row.CompositeTypeId) && row.ScopeId != null, ct);
        }

        async Task<HashSet<Guid>> ReadSetsWithProfilesAsync(IEnumerable<Guid> setIds)
        {
            var ids = setIds.Distinct().ToArray();
            if (ids.Length == 0) return [];
            var profileTypes = beforeProfiles.Where(profile => profile.TypeId is not null)
                .ToDictionary(profile => profile.Level, profile => profile.TypeId);
            if (profileTypes.Count == 0) return [];
            var profileScopes = (await ReadProfilesAsync()).Where(row =>
                    profileTypes.GetValueOrDefault(row.ScopeLevel) == row.CompositeTypeId)
                .Select(row => (row.ScopeLevel, row.ScopeId)).ToHashSet();
            if (profileScopes.Count == 0) return [];
            var result = new HashSet<Guid>();
            foreach (var setId in ids)
            {
                var ancestry = await scopes.AncestorsAsync(new(CatalogScope.Set, setId));
                if (profileScopes.Contains((CatalogScope.Set, ancestry.SetId))
                    || profileScopes.Contains((CatalogScope.Section, ancestry.SectionId))
                    || profileScopes.Contains((CatalogScope.Construction, ancestry.ConstructionId))) result.Add(setId);
            }
            return result;
        }
    }

    private async Task<HashSet<Guid>> UnverifiedLinksAsync(IReadOnlyList<DomainObject> rows,
        IReadOnlyList<MaterialQualityLink> links, MaterialScopes scopes, CancellationToken ct)
    {
        // Реквизиты не содержат строки источника. Для проверки берём владельцев действующих привязок.
        var bindings = await bindingReader.ReadAsync(ct);
        if (bindings.Count == 0) return [];
        var owners = bindings.Select(binding => binding.OwnerId).ToHashSet();
        var boundSets = rows.Where(row => row.IsDocument && row.ScopeLevel == CatalogScope.Set && owners.Contains(row.Id))
            .Select(row => row.ScopeId).OfType<Guid>();
        return await VisibleLinksAsync(boundSets, links, scopes);
    }

    private static async Task<HashSet<Guid>> VisibleLinksAsync(IEnumerable<Guid> sets,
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

    private sealed record KeyShape(string[] Fields, string? QualityField, MaterialKeySchema Schema, HashSet<Guid> Containers,
        IReadOnlyDictionary<Guid, DocumentType> Types)
    {
        private readonly Dictionary<Guid, GenerationContext.SchemaKeyComparer> documentComparers = [];

        public GenerationContext.SchemaKeyComparer DocumentKeyComparer(Guid typeId)
        {
            if (!documentComparers.TryGetValue(typeId, out var comparer))
                documentComparers[typeId] = comparer = new(DocumentTypeSchemaReader.EffectiveFields(typeId, Types)
                    .Select(field => field.Key));
            return comparer;
        }
    }

    private static bool HasChangedDocumentKeyAliases(Guid changedType, KeyShape before, KeyShape after) =>
        after.Types.Keys.Where(typeId => DocumentTypeSchemaReader.IsSameOrDescendant(typeId, changedType, after.Types))
            .Any(typeId => !before.DocumentKeyComparer(typeId).HasSameCaseRules(after.DocumentKeyComparer(typeId)));

    private static KeyShape ReadShape(IReadOnlyList<DocumentType> types)
    {
        var schema = new MaterialKeySchema(types);
        return new(MaterialIdentity.KeysOf(types), MaterialIdentity.QualityDocFieldOf(types), schema,
            schema.MaterialContainers(), types.ToDictionary(type => type.Id));
    }

    private static bool HasChangedMaterialTypes(IReadOnlyList<DocumentType> before, IReadOnlyList<DocumentType> after)
    {
        var previous = MaterialTypes(before);
        var proposed = MaterialTypes(after);
        return previous.Count != proposed.Count || previous.Any(pair => !proposed.TryGetValue(pair.Key, out var fields)
            || !pair.Value.SequenceEqual(fields));
    }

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

    private static MaterialRows ReadMaterialRows(DomainObject row, KeyShape shape, KeyShape other,
        MaterialDocumentFields fields, ScopeAncestry scope, JsonElement profiles, string catalogMarker, MaterialRows? previous = null)
    {
        var document = row.IsDocument;
        var rootType = row.CompositeTypeId;
        var data = fields.EffectiveData(row, scope, rejectMalformed: !document);
        var root = new MaterialRowPath("", "", false, null);
        var rows = new MaterialRows();
        if (!document)
            Walk(data, rootType, root, -1, 0, null);
        else if (data.ValueKind == JsonValueKind.Object && !data.TryGetProperty("$ref", out _))
        {
            var comparer = shape.DocumentKeyComparer(rootType);
            var external = new Dictionary<string, string>(comparer);
            var context = MaterialDocumentFields.DocumentContext(data, row.Facet!.PluginData.RootElement, comparer, external);
            context.SetExternalValue(LevelProfiles.ContextKey, profiles);
            external[LevelProfiles.ContextKey] = LevelProfiles.ContextKey;
            foreach (var (key, value) in context.Data)
                if (value is JsonElement field)
                {
                    var storedKey = context.RequisiteKey(key) ?? external.GetValueOrDefault(key, key);
                    Walk(field, shape.Schema.ContextFieldType(rootType, key),
                        AppendDocumentField(root, rootType, storedKey), 0, 0, null);
                }
        }
        return rows;

        MaterialRowPath AppendDocumentField(MaterialRowPath path, Guid type, string key) =>
            path.Append(key, shape.DocumentKeyComparer(type).AllowsCaseAlias(key)
                && other.DocumentKeyComparer(type).AllowsCaseAlias(key));

        void Walk(JsonElement value, Guid? declaredType, MaterialRowPath path, int depth, int refDepth, int? instancePass)
        {
            if (depth >= MaterialKeySchema.MaxDepth) return;
            var resolved = fields.ResolveValue(value, scope, shape.DocumentKeyComparer, refDepth, instancePass, catalogMarker);
            value = resolved.Value;
            refDepth = resolved.RefDepth;
            instancePass = resolved.InstancePass;
            if (value.ValueKind == JsonValueKind.Array)
            {
                var index = 0;
                foreach (var item in value.EnumerateArray())
                    Walk(item, declaredType, path.Append($"{index++}"), depth + 1, refDepth, instancePass);
                return;
            }
            if (value.ValueKind != JsonValueKind.Object || value.TryGetProperty("$ref", out _)) return;
            var type = shape.Schema.TypeOf(value, declaredType);
            var candidate = document || type is { } id && shape.Schema.IsMaterial(id);
            if (candidate && !HasQuality())
            {
                var keys = MaterialIdentity.MatchKeysOf(value, shape.Fields, shape.Schema.ReferenceFields(type), catalogMarker, ResolvePart);
                if (keys.InPriorityOrder().Any() || previous?.Contains(path) == true) rows.Add(path, keys);
            }
            foreach (var property in value.EnumerateObject())
            {
                if (property.NameEquals(catalogMarker) || depth >= 0 && property.Name == shape.QualityField) continue;
                var childType = shape.Schema.FieldType(type, property.Name);
                if (document || childType is not null)
                {
                    var childPath = resolved.Source is { } source && source.FieldKeys.TryGetValue(property.Name, out var storedKey)
                        ? AppendDocumentField(path, source.TypeId, storedKey) : path.Append(property.Name);
                    Walk(property.Value, childType, childPath, depth + 1, refDepth, instancePass);
                }
            }

            bool HasQuality() => shape.QualityField is { } field && value.TryGetProperty(field, out var quality)
                && MaterialIdentity.HasQualityValue(ResolvePart(quality));

            JsonElement ResolvePart(JsonElement part) =>
                fields.ResolveValue(part, scope, shape.DocumentKeyComparer, refDepth, instancePass, catalogMarker).Value;
        }
    }

    private sealed class MaterialRowPath(string exact, string segment, bool allowsAlias, MaterialRowPath? parent)
    {
        public string Exact { get; } = exact;
        private string Segment { get; } = segment;
        private bool AllowsAlias { get; } = allowsAlias;
        private MaterialRowPath? Parent { get; } = parent;

        public MaterialRowPath Append(string key, bool allowsAlias = false) =>
            new($"{Exact}/{Escape(key)}", key, allowsAlias, this);

        public bool Matches(MaterialRowPath other)
        {
            MaterialRowPath? left = this;
            MaterialRowPath? right = other;
            while (left is not null && right is not null)
            {
                if (left.Segment != right.Segment && (!left.AllowsAlias || !right.AllowsAlias
                        || !StringComparer.OrdinalIgnoreCase.Equals(left.Segment, right.Segment))) return false;
                left = left.Parent;
                right = right.Parent;
            }
            return left is null && right is null;
        }

        private static string Escape(string key) =>
            key.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
    }

    private sealed class MaterialRows
    {
        private readonly Dictionary<string, Row> exact = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<string>> byFoldedPath = new(StringComparer.OrdinalIgnoreCase);

        public void Add(MaterialRowPath path, MaterialMatchKeys keys)
        {
            var row = new Row(path, keys);
            if (!exact.TryAdd(path.Exact, row))
            {
                exact[path.Exact] = row;
                return;
            }
            if (!byFoldedPath.TryGetValue(path.Exact, out var sameLetters))
                byFoldedPath.Add(path.Exact, sameLetters = []);
            sameLetters.Add(path.Exact);
        }

        public bool Contains(MaterialRowPath path) => exact.ContainsKey(path.Exact) || MatchingRows(path).Any();

        public IEnumerable<KeyChange> ChangesTo(MaterialRows next, MaterialScope scope)
        {
            var matched = new HashSet<string>(StringComparer.Ordinal);
            foreach (var before in exact.Values)
            {
                // Сначала сохраняем точный путь, даже если сменился тип или источник поля.
                var remains = next.exact.TryGetValue(before.Path.Exact, out var after)
                    || TryMatchAlias(next, before.Path, matched, out after);
                if (remains) matched.Add(after.Path.Exact);
                yield return new(before.Keys, remains ? after.Keys : EmptyKeys, scope, !remains);
            }
            foreach (var after in next.exact.Values)
                if (!matched.Contains(after.Path.Exact)) yield return new(EmptyKeys, after.Keys, scope, false);
        }

        private bool TryMatchAlias(MaterialRows next, MaterialRowPath path, HashSet<string> matched, out Row after)
        {
            foreach (var candidate in next.MatchingRows(path))
            {
                if (exact.ContainsKey(candidate.Path.Exact) || matched.Contains(candidate.Path.Exact)) continue;
                after = candidate;
                return true;
            }
            after = default;
            return false;
        }

        private IEnumerable<Row> MatchingRows(MaterialRowPath path) =>
            byFoldedPath.TryGetValue(path.Exact, out var sameLetters)
                ? sameLetters.Select(key => exact[key]).Where(row => path.Matches(row.Path)) : [];

        private readonly record struct Row(MaterialRowPath Path, MaterialMatchKeys Keys);
    }

    private sealed record KeyChange(MaterialMatchKeys Before, MaterialMatchKeys After, MaterialScope Scope, bool Removed);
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
        var removedUses = new HashSet<(Guid LinkId, MaterialScope View)>();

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
                // Исчезнувшая строка не создаёт новое назначение. Та же связь может остаться
                // победителем для другой строки в этой области.
                if (row.Removed)
                {
                    if (winner is not null) removedUses.Add((winner.Id, view));
                    continue;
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
        var retainedUses = new HashSet<(Guid LinkId, MaterialScope View)>();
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
            if (winner is not null && removedUses.Contains((winner.Id, view)))
                retainedUses.Add((winner.Id, view));
        }
        lost.UnionWith(removedUses.Where(use => !retainedUses.Contains(use)).Select(use => use.LinkId));
        affected.UnionWith(lost);
        affected.UnionWith(conflicting);
        affected.UnionWith(unverified);
        return (affected.Count, lost.Count, conflicting.Count);
    }

    private sealed class MaterialScopes(IRepository<DocumentSet> sets, IRepository<Section> sections, CancellationToken ct)
    {
        private readonly Dictionary<MaterialScope, ScopeAncestry> ancestry = [];

        public async ValueTask<ScopeAncestry> AncestorsAsync(MaterialScope scope)
        {
            if (!ancestry.TryGetValue(scope, out var parents))
                ancestry[scope] = parents = await ScopeAncestry.ResolveAsync(scope.Level, scope.Id, sets, sections, ct);
            return parents;
        }

        public async ValueTask<bool> VisibleAsync(MaterialScope source, MaterialScope view)
        {
            if (source.Level == CatalogScope.System) return true;
            if (source.Level < view.Level || source.Id is null) return false;
            if (source.Level == view.Level) return source.Id == view.Id;
            var parents = await AncestorsAsync(view);
            return source.Level switch
            {
                CatalogScope.Construction => source.Id == parents.ConstructionId,
                CatalogScope.Section => source.Id == parents.SectionId,
                _ => false,
            };
        }
    }
}
