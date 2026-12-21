using System.Text.Json;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Catalog;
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
    IRepository<DomainObject> objectRepo,
    IScopeSubtree subtree,
    IEffectiveDataSetBindingReader bindingReader
) : IRequestHandler<MaterialIdentityImpactQuery, MaterialIdentityImpact>
{
    public async ValueTask<MaterialIdentityImpact> Handle(MaterialIdentityImpactQuery query, CancellationToken ct)
    {
        var types = await typeRepo.GetAllAsync(ct);
        var proposed = types.Select(type => type.Id == query.TypeId ? type.WithSchema(query.DraftSchema) : type).ToArray();
        var before = ReadShape(types);
        var after = ReadShape(proposed);
        var keyShapeChanged = !before.Fields.SequenceEqual(after.Fields) || before.QualityField != after.QualityField;
        var schemaChanged = keyShapeChanged || HasChangedMaterialTypes(types, proposed)
            || before.Schema.HasChangedMaterialPaths(after.Schema, before.Containers, after.Containers);
        var untypedFieldsChanged = !before.Schema.SameUntypedReferenceFields(after.Schema);
        var untypedPathsChanged = before.Schema.HasChangedUntypedPaths(after.Schema);
        if (!schemaChanged && !untypedFieldsChanged && !untypedPathsChanged && query.Changes is not { Count: > 0 })
            return new(false, before.Fields, after.Fields, 0);

        var replacements = (query.Changes ?? []).ToDictionary(change => change.RecordId, change => change.Data);
        var containers = before.Containers.Union(after.Containers).ToArray();
        var documentTypes = types.Where(type => type.Kind == DocumentTypeKind.Document).Select(type => type.Id).ToHashSet();
        var rows = await objectRepo.FindAsync(row => containers.Contains(row.CompositeTypeId)
            || row.ScopeLevel == CatalogScope.Set && documentTypes.Contains(row.CompositeTypeId), ct);
        var candidates = new List<KeyChange>();
        foreach (var row in rows)
        {
            var scope = new MaterialScope(row.ScopeLevel, row.ScopeId);
            var document = scope.Level == CatalogScope.Set && scope.Id is not null && documentTypes.Contains(row.CompositeTypeId);
            var old = ReadMaterialRows(row.Data.RootElement, row.CompositeTypeId, before, document);
            var next = ReadMaterialRows(replacements.GetValueOrDefault(row.Id, row.Data.RootElement),
                row.CompositeTypeId, after, document);
            foreach (var key in old.Keys.Union(next.Keys))
                candidates.Add(new(old.GetValueOrDefault(key, EmptyKeys), next.GetValueOrDefault(key, EmptyKeys), scope));
        }
        if (!schemaChanged && !untypedFieldsChanged && !candidates.Any(row => row.Before != row.After))
            return new(false, before.Fields, after.Fields, 0);

        var links = await linkRepo.GetAllAsync(ct);
        var scopes = new MaterialScopes(subtree, ct);
        var unverified = links.Count > 0 && keyShapeChanged
            ? await UnverifiedLinksAsync(documentTypes, links, scopes, ct) : [];
        var effects = await AssessAsync(links, candidates, keyShapeChanged, after.QualityField is not null, scopes, unverified);
        return new(true, before.Fields, after.Fields, effects.Affected, effects.Lost, effects.Conflicting, unverified.Count);
    }

    private async Task<HashSet<Guid>> UnverifiedLinksAsync(IReadOnlySet<Guid> documentTypes,
        IReadOnlyList<MaterialQualityLink> links, MaterialScopes scopes, CancellationToken ct)
    {
        // Реквизиты не содержат строки источника. Для проверки берём владельцев действующих привязок.
        var bindings = await bindingReader.ReadAsync(ct);
        if (bindings.Count == 0) return [];
        var owners = bindings.Select(binding => binding.OwnerId).Distinct().ToArray();
        var documents = await objectRepo.FindAsync(row => owners.Contains(row.Id) && row.ScopeLevel == CatalogScope.Set
            && documentTypes.Contains(row.CompositeTypeId), ct);
        var unverified = new HashSet<Guid>();
        foreach (var set in documents.Select(row => row.ScopeId).OfType<Guid>().Distinct())
            foreach (var link in links)
                if (await scopes.VisibleAsync(MaterialScope.Of(link), new(CatalogScope.Set, set)))
                    unverified.Add(link.Id);
        return unverified;
    }

    private static readonly MaterialMatchKeys EmptyKeys = new("", "");

    private sealed record KeyShape(string[] Fields, string? QualityField, MaterialKeySchema Schema, HashSet<Guid> Containers);

    private static KeyShape ReadShape(IReadOnlyList<DocumentType> types)
    {
        var schema = new MaterialKeySchema(types);
        return new(MaterialIdentity.KeysOf(types), MaterialIdentity.QualityDocFieldOf(types), schema, schema.MaterialContainers());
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

    private static Dictionary<string, MaterialMatchKeys> ReadMaterialRows(JsonElement data, Guid rootType,
        KeyShape shape, bool document)
    {
        var rows = new Dictionary<string, MaterialMatchKeys>(StringComparer.Ordinal);
        Walk(data, rootType, "", -1);
        return rows;

        void Walk(JsonElement value, Guid? declaredType, string path, int depth)
        {
            if (depth >= MaterialKeySchema.MaxDepth) return;
            if (value.ValueKind == JsonValueKind.Array)
            {
                var index = 0;
                foreach (var item in value.EnumerateArray()) Walk(item, declaredType, $"{path}/{index++}", depth + 1);
                return;
            }
            if (value.ValueKind != JsonValueKind.Object || value.TryGetProperty("$ref", out _)) return;
            var type = shape.Schema.TypeOf(value, declaredType);
            var candidate = document ? depth >= 0 : type is { } id && shape.Schema.IsMaterial(id);
            if (candidate && (shape.QualityField is null || !MaterialIdentity.HasQualityDoc(value, shape.QualityField)))
            {
                var keys = MaterialIdentity.MatchKeysOf(value, shape.Fields, shape.Schema.ReferenceFields(type));
                if (keys.InPriorityOrder().Any()) rows[path] = keys;
            }
            foreach (var property in value.EnumerateObject())
            {
                if (depth >= 0 && property.Name == shape.QualityField) continue;
                var childType = document && depth < 0 ? shape.Schema.ContextFieldType(rootType, property.Name)
                    : shape.Schema.FieldType(type, property.Name);
                if (document || childType is not null)
                    Walk(property.Value, childType, $"{path}/{EscapePath(property.Name)}", depth + 1);
            }
        }
    }

    private static string EscapePath(string key) => key.Replace("~", "~0", StringComparison.Ordinal)
        .Replace("/", "~1", StringComparison.Ordinal);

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
