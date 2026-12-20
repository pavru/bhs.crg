using System.Text.Json;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Application.Resolution;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Objects;
using BHS.CRG.Domain.Schema;
using BHS.CRG.Infrastructure.Common;
using BHS.CRG.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Infrastructure.Generation;

/// <summary>
/// Реализация единого резолвера «строка→объект» (issue #183). Read-only: только запрос к
/// <see cref="AppDbContext.DomainObjects"/> (AsNoTracking), без каких-либо write-путей.
/// Кэши живут в пределах scoped-времени жизни (один запрос/генерация): скоп-цепочки, типы, индексы.
/// </summary>
public sealed class ObjectResolver(AppDbContext db) : IObjectResolver
{
    /// <summary>Разделитель компонентов составного ключа — Unit Separator (U+001F): не встречается
    /// в пользовательских данных, экранирование не нужно. Ключ внутренний, человекочитаемость не важна.</summary>
    private const char CompositeSeparator = '\u001F';

    private readonly Dictionary<(CatalogScope, Guid?), ScopeChain> _chains = [];
    private readonly Dictionary<(Guid, CatalogScope, Guid?), TypeIndex> _indexes = [];
    private List<DocumentType>? _allTypes;

    public async Task<ObjectMatch?> ResolveAsync(ObjectMatchRequest req, CatalogScope scopeLevel, Guid? scopeId, CancellationToken ct = default)
    {
        var index = await GetIndexAsync(req.TypeId, scopeLevel, scopeId, ct);
        return index.Match(req);
    }

    public async Task<ObjectMatch?> ResolveFreshAsync(ObjectMatchRequest req, CatalogScope scopeLevel, Guid? scopeId, CancellationToken ct = default)
    {
        // Мимо обоих кэшей: и цепочка уровней, и типы читаются заново — вопрос задают перед записью.
        var chain = await ScopeChains.LoadForScopeAsync(db, scopeLevel, scopeId, ct);
        var allTypes = await db.DocumentTypes.AsNoTracking().ToListAsync(ct);

        // Ключа нет — и совпасть нечему: записи типа не читаем вовсе (ревью PR #1229). Вопрос задаёт
        // каждое создание записи, а у большинства типов полей идентичности нет; читать ради него все
        // записи типа вместе с их данными (у организаций там картинки) было бы платой ни за что.
        if (req.Strategy == ObjectMatchStrategy.IdentityKey)
        {
            var type = allTypes.FirstOrDefault(t => t.Id == req.TypeId);
            var keys = type is null ? [] : IdentityFieldKeys(type, allTypes);
            if (req.Fields is null
                || BuildCompositeKey(keys, f => req.Fields.TryGetValue(f, out var v) ? v : null) is null)
                return null;
        }
        return (await BuildIndexAsync(req.TypeId, chain, allTypes, ct)).Match(req);
    }

    public async Task<IReadOnlyList<ObjectMatch?>> ResolveManyAsync(
        IReadOnlyList<ObjectMatchRequest> reqs, CatalogScope scopeLevel, Guid? scopeId, CancellationToken ct = default)
    {
        var result = new List<ObjectMatch?>(reqs.Count);
        foreach (var req in reqs)
            result.Add(await ResolveAsync(req, scopeLevel, scopeId, ct));
        return result;
    }

    private async Task<ScopeChain> GetChainAsync(CatalogScope scopeLevel, Guid? scopeId, CancellationToken ct)
    {
        var key = (scopeLevel, scopeId);
        if (_chains.TryGetValue(key, out var cached)) return cached;
        var chain = await ScopeChains.LoadForScopeAsync(db, scopeLevel, scopeId, ct);
        _chains[key] = chain;
        return chain;
    }

    private async Task<List<DocumentType>> AllTypesAsync(CancellationToken ct) =>
        _allTypes ??= await db.DocumentTypes.AsNoTracking().ToListAsync(ct);

    private async Task<TypeIndex> GetIndexAsync(Guid typeId, CatalogScope scopeLevel, Guid? scopeId, CancellationToken ct)
    {
        var cacheKey = (typeId, scopeLevel, scopeId);
        if (_indexes.TryGetValue(cacheKey, out var cached)) return cached;

        var index = await BuildIndexAsync(
            typeId, await GetChainAsync(scopeLevel, scopeId, ct), await AllTypesAsync(ct), ct);
        _indexes[cacheKey] = index;
        return index;
    }

    private async Task<TypeIndex> BuildIndexAsync(Guid typeId, ScopeChain chain, List<DocumentType> allTypes, CancellationToken ct)
    {
        var typeIds = DescendantTypeIds(typeId, allTypes); // сам тип + подтипы (paste-совместимо)

        // Кандидаты — только объекты общих данных (Facet==null) нужных типов в скоп-поддереве;
        // scope-фильтр в SQL, приоритет узкого scope — в памяти (first-wins при построении индексов).
        var candidates = await db.DomainObjects.AsNoTracking()
            .Where(o => o.Facet == null && typeIds.Contains(o.CompositeTypeId) &&
                ((o.ScopeLevel == CatalogScope.Set && o.ScopeId == chain.SetId) ||
                 (o.ScopeLevel == CatalogScope.Section && o.ScopeId == chain.SectionId) ||
                 (o.ScopeLevel == CatalogScope.Construction && o.ScopeId == chain.ConstructionId) ||
                 o.ScopeLevel == CatalogScope.System))
            .ToListAsync(ct);
        // Сначала действующие, потом уровень (Set=1 … System=5): индексы ниже строятся «первый
        // побеждает», и архивная запись комплекта не должна заслонять действующую системную
        // (issue #1185). Архивные в запросе остаются — совпадение с ними звавший обязан увидеть.
        candidates = candidates.OrderBy(o => o.IsArchived).ThenBy(o => (int)o.ScopeLevel).ToList();

        return TypeIndex.Build(candidates, allTypes);
    }

    /// <summary>Тип + все его потомки по цепочке ParentId.</summary>
    private static HashSet<Guid> DescendantTypeIds(Guid rootId, List<DocumentType> all)
    {
        var result = new HashSet<Guid> { rootId };
        bool grew = true;
        while (grew)
        {
            grew = false;
            foreach (var t in all)
                if (t.ParentId is { } p && result.Contains(p) && result.Add(t.Id)) grew = true;
        }
        return result;
    }

    /// <summary>
    /// identity-поля типа в ПОРЯДКЕ КОМПОНЕНТОВ ключа (наследование-aware, ближний тип первым):
    /// сначала номер из параметра тэга («identity:1»), затем поля без номера в порядке схемы
    /// (issue #583). Порядок полей в схеме задан ради формы ввода — привязывать к нему состав ключа
    /// значило бы менять ключи всех объектов при перестановке полей местами.
    /// </summary>
    private static IReadOnlyList<string> IdentityFieldKeys(DocumentType type, IReadOnlyList<DocumentType> all) =>
        SchemaTags.OrderedKeysWithTag(type, all, FunctionalTag.Identity);

    /// <summary>Составной ключ из значений полей (порядок = identityKeys). Пустой компонент → null
    /// (строгий режим: не индексируем/не ищем частичный ключ — иначе ложные слияния).</summary>
    private static string? BuildCompositeKey(IReadOnlyList<string> identityKeys, Func<string, string?> read)
    {
        if (identityKeys.Count == 0) return null;
        var parts = new string[identityKeys.Count];
        for (var i = 0; i < identityKeys.Count; i++)
        {
            var norm = MatchKeyNormalizer.Normalize(read(identityKeys[i]));
            if (norm.Length == 0) return null;
            parts[i] = norm;
        }
        return string.Join(CompositeSeparator, parts);
    }

    private static string? ReadField(JsonDocument data, string field)
    {
        var root = data.RootElement;
        return root.ValueKind == JsonValueKind.Object && root.TryGetProperty(field, out var el)
            ? ObjectMatchRequest.MatchText(el) : null;
    }

    /// <summary>Индекс кандидатов одного (тип, scope): упорядоченный список + lookup по имени/составному ключу.</summary>
    private sealed class TypeIndex
    {
        private readonly List<DomainObject> _candidates;
        private readonly Dictionary<string, ObjectMatch> _byName;
        private readonly Dictionary<string, ObjectMatch> _byIdentity;
        private readonly IReadOnlyList<DocumentType> _allTypes;
        private readonly Dictionary<Guid, IReadOnlyList<string>> _identityKeysByType;

        private TypeIndex(List<DomainObject> candidates, Dictionary<string, ObjectMatch> byName,
            Dictionary<string, ObjectMatch> byIdentity, IReadOnlyList<DocumentType> allTypes,
            Dictionary<Guid, IReadOnlyList<string>> identityKeysByType)
        {
            _candidates = candidates;
            _byName = byName;
            _byIdentity = byIdentity;
            _allTypes = allTypes;
            _identityKeysByType = identityKeysByType;
        }

        public static TypeIndex Build(List<DomainObject> candidates, IReadOnlyList<DocumentType> allTypes)
        {
            var byName = new Dictionary<string, ObjectMatch>();
            var byIdentity = new Dictionary<string, ObjectMatch>();
            var identityKeysByType = new Dictionary<Guid, IReadOnlyList<string>>();

            foreach (var c in candidates) // уже в порядке приоритета → TryAdd = первый побеждает
            {
                var match = new ObjectMatch(c.Id, c.IsArchived);
                var name = MatchKeyNormalizer.Normalize(c.DisplayName);
                if (name.Length > 0) byName.TryAdd(name, match);
                foreach (var a in c.Aliases)
                {
                    var an = MatchKeyNormalizer.Normalize(a);
                    if (an.Length > 0) byName.TryAdd(an, match);
                }

                if (!identityKeysByType.TryGetValue(c.CompositeTypeId, out var idKeys))
                {
                    var type = allTypes.FirstOrDefault(t => t.Id == c.CompositeTypeId);
                    idKeys = type is null ? [] : IdentityFieldKeys(type, allTypes);
                    identityKeysByType[c.CompositeTypeId] = idKeys;
                }
                var ck = BuildCompositeKey(idKeys, f => ReadField(c.Data, f));
                if (ck is not null) byIdentity.TryAdd(ck, match);
            }

            // Предвычисленные identity-ключи по типу переиспользуем и для lookup-стороны (IdentityKey).
            return new TypeIndex(candidates, byName, byIdentity, allTypes, identityKeysByType);
        }

        public ObjectMatch? Match(ObjectMatchRequest req)
        {
            switch (req.Strategy)
            {
                case ObjectMatchStrategy.Field:
                {
                    if (req.FieldKey is null) return null;
                    var needle = MatchKeyNormalizer.Normalize(req.Value);
                    if (needle.Length == 0) return null;
                    foreach (var c in _candidates) // порядок приоритета → первый = действующий и узкий
                    {
                        var hay = ReadField(c.Data, req.FieldKey);
                        if (hay is not null && MatchKeyNormalizer.Normalize(hay) == needle)
                            return new ObjectMatch(c.Id, c.IsArchived);
                    }
                    return null;
                }
                case ObjectMatchStrategy.Name:
                {
                    var n = MatchKeyNormalizer.Normalize(req.Value);
                    return n.Length > 0 && _byName.TryGetValue(n, out var g) ? g : null;
                }
                case ObjectMatchStrategy.IdentityKey:
                {
                    if (req.Fields is null) return null;
                    var idKeys = IdentityKeysForType(req.TypeId);
                    var ck = BuildCompositeKey(idKeys, f => req.Fields.TryGetValue(f, out var v) ? v : null);
                    return ck is not null && _byIdentity.TryGetValue(ck, out var g) ? g : null;
                }
                default:
                    return null;
            }
        }

        private IReadOnlyList<string> IdentityKeysForType(Guid typeId)
        {
            if (_identityKeysByType.TryGetValue(typeId, out var cached)) return cached;
            var type = _allTypes.FirstOrDefault(t => t.Id == typeId);
            var keys = type is null ? [] : IdentityFieldKeys(type, _allTypes);
            _identityKeysByType[typeId] = keys;
            return keys;
        }
    }
}
