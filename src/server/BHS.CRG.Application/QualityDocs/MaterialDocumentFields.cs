using System.Text.Json;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Generation;
using BHS.CRG.Application.Objects;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Objects;

namespace BHS.CRG.Application.QualityDocs;

/// <summary>Сохранённые источники и замены реквизитов для внутреннего предпросчёта ключей.</summary>
internal sealed class MaterialDocumentFields(MaterialDocumentFields.Sources sources, bool draft)
{
    // Сохранённые ссылки проходят начальное раскрытие и повторные проходы перед подбором.
    public const int MaxPreparedReferenceDepth = (1 + RefReader.QualityInputReferencePasses) * RefReader.MaxReferenceDepth;

    public sealed class Sources(IReadOnlyDictionary<Guid, JsonElement> replacements,
        IRepository<DomainObject> objectRepo, IDocumentReferenceSourceReader documentReader,
        IRepository<QualityDocument> qualityRepo)
    {
        private readonly Dictionary<Guid, DomainObject> objects = [];
        private readonly Dictionary<Guid, QualityDocument> library = [];
        private readonly HashSet<Guid> asked = [];
        private readonly HashSet<Guid> askedWhole = [];
        private readonly HashSet<(Guid Id, bool Whole)> missing = [];
        private readonly Dictionary<(Guid Id, ScopeAncestry Scope, bool Draft), (int Remaining, InheritanceWalk? Walk)>
            catalogReads = [];

        private sealed class InheritanceWalk
        {
            public List<JsonElement> Data { get; } = [];
            public HashSet<Guid> Seen { get; } = [];
            public Guid NextBase { get; set; }
        }

        public DomainObject? FindObject(Guid id)
        {
            if (objects.TryGetValue(id, out var row)) return row;
            if (!asked.Contains(id)) missing.Add((id, false));
            return null;
        }

        public DomainObject? LoadedObject(Guid id) => objects.GetValueOrDefault(id);

        public DomainObject? FindCatalog(Guid id, ScopeAncestry scope, bool draft, int remaining)
        {
            var row = FindObject(id);
            if (row is null && !asked.Contains(id)) QueueCatalogTail(id, scope, draft, remaining);
            return row;
        }

        public (JsonElement Data, Guid TypeId)? ResolveCatalog(Guid id, ScopeAncestry scope, bool draft, int remaining)
        {
            if (FindCatalog(id, scope, draft, remaining) is not { } row) return null;
            var data = EffectiveData(row, scope, draft, rejectMalformed: true, out var complete);
            if (!complete) QueueCatalogTail(id, scope, draft, remaining);
            return data.ValueKind == JsonValueKind.Object ? (data, row.CompositeTypeId) : null;
        }

        private void QueueCatalogTail(Guid id, ScopeAncestry scope, bool draft, int remaining, InheritanceWalk? walk = null)
        {
            if (remaining <= 1) return;
            var key = (id, scope, draft);
            var queued = catalogReads.GetValueOrDefault(key);
            catalogReads[key] = (Math.Max(remaining, queued.Remaining), walk ?? queued.Walk);
        }

        public QualityDocument? FindLibraryDocument(Guid id)
        {
            if (library.TryGetValue(id, out var doc)) return doc;
            if (!askedWhole.Contains(id)) missing.Add((id, true));
            return null;
        }

        public async Task LoadInitialAsync(IEnumerable<DomainObject> rows, CancellationToken ct)
        {
            foreach (var row in rows.DistinctBy(row => row.Id))
            {
                objects[row.Id] = row;
                asked.Add(row.Id);
                if (row.Facet is not null) askedWhole.Add(row.Id);
            }
            await LoadAsync(objects.Values.ToArray(), MaxPreparedReferenceDepth, ct);
        }

        // Для поздних каталожных ссылок резолвер передаёт остаток бюджета каждой цепочки.
        public Task<bool> LoadMissingAsync(CancellationToken ct) => LoadAsync([], 0, ct);

        private async Task<bool> LoadAsync(IReadOnlyList<DomainObject> pending, int eagerReferenceDepth, CancellationToken ct)
        {
            IReadOnlyList<QualityDocument> pendingLibrary = [];
            var loaded = false;
            while (pending.Count > 0 || pendingLibrary.Count > 0 || missing.Count > 0)
            {
                var chains = catalogReads.ToArray();
                catalogReads.Clear();
                var followReferences = eagerReferenceDepth > 0;
                if (followReferences) eagerReferenceDepth--;
                var references = pending.SelectMany(row => SourcesIn(row.Data.RootElement, followReferences)
                        .Concat(SourcesIn(row.Facet?.PluginData.RootElement ?? default, followReferences))
                        .Concat(SourcesIn(replacements.GetValueOrDefault(row.Id), followReferences)))
                    .Concat(pendingLibrary.SelectMany(doc => SourcesIn(doc.Requisites.RootElement, followReferences)))
                    .Concat(missing).ToArray();
                missing.Clear();
                var wholeIds = references.Where(source => source.Whole).Select(source => source.Id).Where(askedWhole.Add).ToArray();
                var documents = wholeIds.Length == 0 ? [] : await documentReader.ReadDocumentReferenceSourcesAsync(wholeIds, ct);
                var libraryIds = wholeIds.Except(documents.Select(doc => doc.Id)).ToArray();
                pendingLibrary = libraryIds.Length == 0 ? [] : await qualityRepo.FindAsync(doc => libraryIds.Contains(doc.Id), ct);
                foreach (var doc in pendingLibrary) library[doc.Id] = doc;
                foreach (var doc in documents) asked.Add(doc.Id);
                var ids = references.Where(source => !source.Whole).Select(source => source.Id).Where(asked.Add).ToArray();
                var linked = ids.Length == 0 ? [] : await objectRepo.FindAsync(row => ids.Contains(row.Id), ct);
                pending = [.. documents, .. linked];
                // Чтение фасета может заменить уже виденную запись более свежими реквизитами.
                var refreshed = documents.Any(row => objects.ContainsKey(row.Id));
                foreach (var row in pending) objects[row.Id] = row;
                foreach (var ((id, scope, draft), (remaining, walk)) in chains)
                    ReadCatalogTail(id, scope, draft, remaining, refreshed ? null : walk);
                loaded |= pending.Count > 0 || pendingLibrary.Count > 0;
            }
            return loaded;
        }

        private void ReadCatalogTail(Guid id, ScopeAncestry scope, bool draft, int remaining, InheritanceWalk? walk)
        {
            for (; remaining > 0; remaining--)
            {
                if (FindCatalog(id, scope, draft, remaining) is not { } row || remaining == 1) break;
                var data = EffectiveData(row, scope, draft, rejectMalformed: true, ref walk, out var complete, requireComplete: true);
                if (!complete)
                {
                    // Дочитанная основа не расходует переход по каталожной ссылке.
                    QueueCatalogTail(id, scope, draft, remaining, walk);
                    break;
                }
                if (CatalogRefs.EntryId(data) is not { } next) break;
                id = next;
            }
        }

        public JsonElement DataOf(DomainObject row, bool draft) =>
            draft ? replacements.GetValueOrDefault(row.Id, row.Data.RootElement) : row.Data.RootElement;

        public JsonElement EffectiveData(DomainObject row, ScopeAncestry scope, bool draft, bool rejectMalformed,
            out bool complete, bool requireComplete = false)
        {
            InheritanceWalk? walk = null;
            return EffectiveData(row, scope, draft, rejectMalformed, ref walk, out complete, requireComplete);
        }

        private JsonElement EffectiveData(DomainObject row, ScopeAncestry scope, bool draft, bool rejectMalformed,
            ref InheritanceWalk? walk, out bool complete, bool requireComplete)
        {
            complete = true;
            var chain = walk;
            walk = null;
            Guid? nextBase = chain?.NextBase;
            if (chain is null)
            {
                var own = DataOf(row, draft);
                if (own.ValueKind != JsonValueKind.Object || BaseRefReader.GetBaseRefId(own) is null) return own;
                chain = new InheritanceWalk();
            }
            while (true)
            {
                if (nextBase is { } id)
                {
                    if (FindObject(id) is not { } parent)
                    {
                        complete = asked.Contains(id);
                        if (!complete && requireComplete)
                        {
                            chain.NextBase = id;
                            walk = chain;
                            return default;
                        }
                        break;
                    }
                    if (!Contains(scope, parent.ScopeLevel, parent.ScopeId)) break;
                    row = parent;
                }
                if (!chain.Seen.Add(row.Id)) break;
                var value = DataOf(row, draft);
                if (rejectMalformed && value.ValueKind != JsonValueKind.Object) return default;
                chain.Data.Add(value);
                nextBase = BaseRefReader.GetBaseRefId(value);
                if (nextBase is null) break;
            }
            chain.Data.Reverse();
            return chain.Data.Aggregate(BaseRefReader.MergeObjects);
        }
    }

    public JsonElement EffectiveData(DomainObject row, ScopeAncestry scope, bool rejectMalformed = false) =>
        sources.EffectiveData(row, scope, draft, rejectMalformed, out _);

    public JsonElement Profiles(ScopeAncestry scope, (CatalogScope Level, string Key, Guid? TypeId)[] types,
        ILookup<(CatalogScope Level, Guid? ScopeId, Guid TypeId), DomainObject> profiles)
    {
        var fields = new Dictionary<string, JsonElement>();
        foreach (var (level, key, typeId) in types)
        {
            var owner = ContainerId(scope, level);
            var row = owner is not null && typeId is { } id ? profiles[(level, owner, id)].FirstOrDefault() : null;
            var value = row is null ? default : EffectiveData(row, scope);
            fields[key] = value.ValueKind == JsonValueKind.Object ? value : EmptyObject;
        }
        return JsonSerializer.SerializeToElement(fields);
    }

    public static GenerationContext DocumentContext(JsonElement data, JsonElement plugin, IEqualityComparer<string> comparer,
        Dictionary<string, string>? externalKeys = null)
    {
        var context = GenerationContext.FromRequisites(data, comparer);
        if (plugin.ValueKind == JsonValueKind.Object)
            foreach (var property in plugin.EnumerateObject())
            {
                context.SetExternalValue(property.Name, property.Value);
                if (externalKeys is not null) externalKeys[property.Name] = property.Name;
            }
        return context;
    }

    public static bool ContainsReference(JsonElement value, IReadOnlySet<string> materialFields, int depth = 0) =>
        IsReference(value) || ReferenceChildren(value, materialFields, depth)
            .Any(child => ContainsReference(child.Value, materialFields, depth + 1));

    public readonly record struct DefaultReferenceContext(MaterialDocumentFields Fields, MaterialKeySchema Schema,
        Func<Guid, GenerationContext.SchemaKeyComparer> Comparer);

    public static bool DefaultSelectionDiffers(JsonElement savedValue, JsonElement draftValue, ScopeAncestry scope,
        DefaultReferenceContext saved, DefaultReferenceContext draft, string catalogMarker,
        IReadOnlyList<string> identityFields, string? qualityField)
    {
        // Генерация подставляет умолчания после первого прохода раскрытия реквизитов.
        var start = (RefReader.MaxReferenceDepth, (int?)null, (Guid?)null);
        var documentSourceKey = RefProvenance.DocumentSourceKey(catalogMarker);
        return Differs(savedValue, draftValue, depth: 0, start, start);

        bool Differs(JsonElement oldNode, JsonElement nextNode, int depth, (int RefDepth, int? InstancePass, Guid? Type) old,
            (int RefDepth, int? InstancePass, Guid? Type) next)
        {
            var previous = saved.Fields.ResolveValue(oldNode, scope, saved.Comparer, old.RefDepth, old.InstancePass, catalogMarker);
            var proposed = draft.Fields.ResolveValue(nextNode, scope, draft.Comparer, next.RefDepth, next.InstancePass, catalogMarker);
            var before = IsReference(previous.Value) ? default : previous.Value;
            var after = IsReference(proposed.Value) ? default : proposed.Value;
            var oldType = saved.Schema.TypeOf(before, old.Type);
            var nextType = draft.Schema.TypeOf(after, next.Type);
            if (Keys(saved, previous, before, oldType) != Keys(draft, proposed, after, nextType)) return true;
            if (depth + 1 >= MaterialKeySchema.MaxDepth) return false;

            // Как при генерации, пропускаем реквизиты «Качества», но проверяем соседние строки.
            return PairedObjectFields(before, after, qualityField).Any(field => CheckChild(field.Before, field.After, field.Key))
                || PairedArrayItems(before, after).Any(item => CheckChild(item.Before, item.After, null));

            bool CheckChild(JsonElement oldChild, JsonElement nextChild, string? key) =>
                (IsContainer(oldChild) || IsContainer(nextChild)) && Differs(oldChild, nextChild, depth + 1,
                    (previous.RefDepth, previous.InstancePass, ChildType(saved.Schema, oldType, key)),
                    (proposed.RefDepth, proposed.InstancePass, ChildType(draft.Schema, nextType, key)));
        }

        MaterialMatchKeys Keys(DefaultReferenceContext context, ResolvedValue resolved, JsonElement row, Guid? type)
        {
            if (row.ValueKind != JsonValueKind.Object || !identityFields.Any(field => row.TryGetProperty(field, out _)))
                return default;
            if (qualityField is not null && row.TryGetProperty(qualityField, out var quality)
                && MaterialIdentity.HasQualityValue(ResolvePart(context, resolved, quality), documentSourceKey)) return default;

            var keys = MaterialIdentity.MatchKeysOf(row, identityFields, context.Schema.ReferenceFields(type), catalogMarker,
                part => ResolvePart(context, resolved, part));
            if (IdentityKey.IsEmpty(keys.Current)) return default;
            return keys.Legacy == keys.Current || IdentityKey.IsEmpty(keys.Legacy) ? new(keys.Current, "") : keys;
        }

        JsonElement ResolvePart(DefaultReferenceContext context, ResolvedValue resolved, JsonElement part) =>
            context.Fields.ResolveValue(part, scope, context.Comparer, resolved.RefDepth, resolved.InstancePass, catalogMarker).Value;

        static bool IsContainer(JsonElement node) => node.ValueKind is JsonValueKind.Object or JsonValueKind.Array;

        static Guid? ChildType(MaterialKeySchema schema, Guid? parent, string? key) =>
            key is null ? parent : schema.FieldType(parent, key);
    }

    private static IEnumerable<(string Key, JsonElement Before, JsonElement After)> PairedObjectFields(
        JsonElement before, JsonElement after, string? excluded)
    {
        var sameValue = before.Equals(after);
        if (before.ValueKind == JsonValueKind.Object)
        {
            foreach (var field in before.EnumerateObject())
            {
                var key = field.Name;
                if (key != excluded) yield return (key, field.Value, sameValue ? field.Value : Property(after, key));
            }
        }
        if (after.ValueKind != JsonValueKind.Object || sameValue) yield break;

        foreach (var field in after.EnumerateObject())
        {
            var key = field.Name;
            if (key != excluded && Property(before, key).ValueKind == JsonValueKind.Undefined)
                yield return (key, default, field.Value);
        }

        static JsonElement Property(JsonElement row, string key) =>
            row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out var value) ? value : default;
    }

    private static IEnumerable<(JsonElement Before, JsonElement After)> PairedArrayItems(JsonElement before, JsonElement after)
    {
        var beforeArray = before.ValueKind == JsonValueKind.Array;
        var afterArray = after.ValueKind == JsonValueKind.Array;
        var left = beforeArray ? before.EnumerateArray() : default;
        var right = afterArray ? after.EnumerateArray() : default;
        while (beforeArray && left.MoveNext())
            yield return (left.Current, afterArray && right.MoveNext() ? right.Current : default);
        while (afterArray && right.MoveNext())
            yield return (default, right.Current);
    }

    private static bool IsReference(JsonElement value) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty("$ref", out _);

    private static IEnumerable<(string? Key, JsonElement Value)> ReferenceChildren(
        JsonElement value, IReadOnlySet<string> materialFields, int depth)
    {
        if (depth >= MaterialKeySchema.MaxDepth) return [];
        if (depth + 1 < MaterialKeySchema.MaxDepth)
            return value.ValueKind switch
            {
                JsonValueKind.Object => value.EnumerateObject().Select(property => ((string?)property.Name, property.Value)),
                JsonValueKind.Array => value.EnumerateArray().Select(item => ((string?)null, item)),
                _ => [],
            };

        // Последняя строка ещё участвует в подборе. Её ключ и «Качество» могут быть ссылками.
        return value.ValueKind == JsonValueKind.Object
            ? value.EnumerateObject().Where(property => materialFields.Contains(property.Name) && IsReference(property.Value))
                .Select(property => ((string?)property.Name, property.Value))
            : [];
    }

    public ResolvedValue ResolveValue(JsonElement value, ScopeAncestry scope,
        Func<Guid, GenerationContext.SchemaKeyComparer> comparer, int refDepth, int? instancePass, string catalogMarker)
    {
        (Guid TypeId, Guid Id)? provenance = null;
        int? catalogPass = null;
        DocumentSource? source = null;
        while (refDepth < MaxPreparedReferenceDepth)
        {
            var beforeFields = refDepth;
            (value, refDepth) = ResolveFields(value, scope, refDepth);
            if (refDepth != beforeFields && (refDepth - 1) / RefReader.MaxReferenceDepth != catalogPass)
                provenance = null;
            if (refDepth >= MaxPreparedReferenceDepth) break;
            var pass = refDepth / RefReader.MaxReferenceDepth;
            if (CatalogRefs.EntryId(value) is { } entryId
                && sources.ResolveCatalog(entryId, scope, draft, MaxPreparedReferenceDepth - refDepth) is { } catalog)
            {
                // Повторный проход ставит тип и UUID первой карточки, раскрытой в этом проходе.
                if (catalogPass != pass)
                {
                    catalogPass = pass;
                    provenance = (catalog.TypeId, entryId);
                }
                value = catalog.Data;
                refDepth++;
                continue;
            }
            if (!RefReader.TryDocumentInstance(value, out var documentId)) break;
            if (instancePass == pass)
            {
                value = RefReader.StripRef(value);
                refDepth = (pass + 1) * RefReader.MaxReferenceDepth;
            }
            else if (ResolveInstance(documentId, scope, comparer) is { } instance)
            {
                if (catalogPass != pass) provenance = null;
                instancePass = pass;
                (value, source) = instance;
                refDepth++;
                if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("$ref", out var kind))
                {
                    // Генерация раскрывает поля документа в этом проходе, а ссылку на его корне — в следующем.
                    var nextPass = (pass + 1) * RefReader.MaxReferenceDepth;
                    value = ResolveRootReferenceFields(value, kind, scope, refDepth, nextPass);
                    refDepth = nextPass;
                    source = null;
                    continue;
                }
            }
            break;
        }
        if (provenance is { } resolved) value = Stamp(value, resolved.TypeId, (catalogMarker, resolved.Id));
        return new(value, refDepth, instancePass, source);
    }

    public readonly record struct ResolvedValue(JsonElement Value, int RefDepth, int? InstancePass, DocumentSource? Source);

    private JsonElement ResolveRootReferenceFields(JsonElement value, JsonElement kind, ScopeAncestry scope,
        int refDepth, int limit)
    {
        var resolvedKind = ResolveReferenceOperand(kind, scope, refDepth, limit);
        if (resolvedKind.ValueKind != JsonValueKind.String) return value;

        ReadOnlySpan<string> operands = resolvedKind.GetString() switch
        {
            "catalog" => ["entryId"],
            "document" => ["instanceId", "fieldKey"],
            "instance" => ["instanceId"],
            _ => []
        };
        if (operands.IsEmpty) return value;

        Dictionary<string, JsonElement>? fields = null;
        if (kind.ValueKind != JsonValueKind.String) (fields = CopyFields())["$ref"] = resolvedKind;
        foreach (var name in operands)
        {
            if (!value.TryGetProperty(name, out var operand) || operand.ValueKind != JsonValueKind.Object) continue;
            // Поля одного документа начинают раскрытие с одной глубины, независимо друг от друга.
            var resolved = ResolveReferenceOperand(operand, scope, refDepth, limit);
            if (resolved.ValueKind is JsonValueKind.String or JsonValueKind.Null)
                (fields ??= CopyFields())[name] = resolved;
        }
        return fields is null ? value : JsonSerializer.SerializeToElement(fields);

        Dictionary<string, JsonElement> CopyFields() =>
            value.EnumerateObject().ToDictionary(field => field.Name, field => field.Value, StringComparer.Ordinal);
    }

    private JsonElement ResolveReferenceOperand(JsonElement value, ScopeAncestry scope, int refDepth, int limit)
    {
        while (value.ValueKind == JsonValueKind.Object && refDepth < limit)
        {
            (value, refDepth) = ResolveFields(value, scope, refDepth, limit);
            if (refDepth >= limit || CatalogRefs.EntryId(value) is not { } id
                || sources.ResolveCatalog(id, scope, draft, limit - refDepth) is not { } catalog) break;
            value = catalog.Data;
            refDepth++;
        }
        return value;
    }

    private (JsonElement Value, int RefDepth) ResolveFields(JsonElement value, ScopeAncestry scope, int refDepth,
        int limit = MaxPreparedReferenceDepth)
    {
        while (refDepth < limit && RefReader.TryDocumentField(value, out var id, out var key)
            && InSet(sources.FindObject(id), scope) is { } source)
        {
            var data = sources.DataOf(source, draft);
            if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(key, out var field)) break;
            refDepth++;
            value = field;
        }
        return (value, refDepth);
    }

    private (JsonElement Data, DocumentSource? Source)? ResolveInstance(Guid id, ScopeAncestry scope,
        Func<Guid, GenerationContext.SchemaKeyComparer> comparer)
    {
        if (scope.SetId is null) return null;
        if (InSet(sources.LoadedObject(id), scope) is { Facet: { } facet } source)
        {
            var data = sources.DataOf(source, draft);
            if (data.ValueKind != JsonValueKind.Object) return null;
            var keyComparer = comparer(source.CompositeTypeId);
            var external = new Dictionary<string, string>(keyComparer);
            var context = DocumentContext(data, facet.PluginData.RootElement, keyComparer, external);
            var fieldKeys = context.Data.Keys.ToDictionary(key => key,
                key => context.RequisiteKey(key) ?? external.GetValueOrDefault(key, key), StringComparer.Ordinal);
            return (Stamp(JsonSerializer.SerializeToElement(context.Data), source.CompositeTypeId),
                new DocumentSource(source.CompositeTypeId, fieldKeys));
        }
        return sources.FindLibraryDocument(id) is { } doc && Contains(scope, doc.Scope, doc.ScopeId)
            ? (QualityDocShape.Build(doc.Requisites.RootElement, doc.DisplayName, doc.DocumentTypeId,
                doc.ScanBlobPath, doc.ScanFileName, doc.ScanMimeType), null)
            : null;
    }

    public sealed record DocumentSource(Guid TypeId, IReadOnlyDictionary<string, string> FieldKeys);

    private static readonly JsonElement EmptyObject = JsonSerializer.SerializeToElement(new Dictionary<string, object>());

    private static DomainObject? InSet(DomainObject? row, ScopeAncestry scope) =>
        scope.SetId is { } set && row is { ScopeLevel: CatalogScope.Set } && row.ScopeId == set ? row : null;

    private static JsonElement Stamp(JsonElement data, Guid type, (string Key, Guid Id)? reference = null)
    {
        if (data.ValueKind != JsonValueKind.Object) return data;
        var fields = new Dictionary<string, JsonElement>();
        foreach (var property in data.EnumerateObject()) fields[property.Name] = property.Value;
        fields[TypeStamper.TypeIdKey] = JsonSerializer.SerializeToElement(type);
        if (reference is { } catalog) fields[catalog.Key] = JsonSerializer.SerializeToElement(catalog.Id);
        return JsonSerializer.SerializeToElement(fields);
    }

    private static bool Contains(ScopeAncestry scope, CatalogScope level, Guid? id) =>
        level == CatalogScope.System || id is not null && ContainerId(scope, level) == id;

    private static Guid? ContainerId(ScopeAncestry scope, CatalogScope level) => level switch
    {
        CatalogScope.Construction => scope.ConstructionId,
        CatalogScope.Section => scope.SectionId,
        CatalogScope.Set => scope.SetId,
        _ => null,
    };

    private static IEnumerable<(Guid Id, bool Whole)> SourcesIn(JsonElement value, bool followReferences = true)
    {
        if (BaseRefReader.GetBaseRefId(value) is { } baseId) yield return (baseId, false);
        if (!followReferences) yield break;
        if (CatalogRefs.EntryId(value) is { } entryId) yield return (entryId, false);
        else if (RefReader.TryDocumentField(value, out var sourceId, out _)) yield return (sourceId, false);
        else if (RefReader.TryDocumentInstance(value, out var documentId)) yield return (documentId, true);
        if (value.ValueKind == JsonValueKind.Object)
            foreach (var property in value.EnumerateObject())
                foreach (var source in SourcesIn(property.Value)) yield return source;
        if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray())
                foreach (var source in SourcesIn(item)) yield return source;
    }
}
