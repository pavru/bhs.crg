using System.Text.Json;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Generation;
using BHS.CRG.Application.Objects;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Objects;
using BHS.CRG.Infrastructure.Common;
using BHS.CRG.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Infrastructure.Generation;

/// <summary>
/// Разрешает $ref-объекты в реквизитах,
/// подмешивает данные сущностей каталога в контекст генерации.
/// </summary>
public partial class EntityResolver(AppDbContext db, IExpressionEvaluator expressionEvaluator) : IEntityResolver
{
    // Предел вложенности САМОГО JSON — защита от патологически глубоких структур (рекурсия обхода).
    // Отдельный и с большим запасом: обычные реквизиты в него не упираются, и расходовать на него
    // бюджет ссылок незачем.
    private const int MaxNodeDepth = 64;

    public Task<GenerationContext> ResolveAsync(DocumentView instance, bool keepRefProvenance = false,
        CancellationToken ct = default) =>
        ResolveAsync(instance, keepRefProvenance ? RefProvenance.EntryIdKey : null, ct);

    public async Task<GenerationContext> ResolveForQualityLinksAsync(DocumentView instance, CancellationToken ct = default)
    {
        var marker = RefProvenance.NewQualityReferenceKey();
        var context = await ResolveAsync(instance, marker, ct);
        context.QualityReferenceKey = marker;
        return context;
    }

    private async Task<GenerationContext> ResolveAsync(DocumentView instance, string? entryProvenanceKey, CancellationToken ct)
    {
        var types = await db.DocumentTypes.AsNoTracking().ToListAsync(ct);
        var typesById = types.ToDictionary(t => t.Id);
        var schemaKeys = DocumentTypeSchemaReader.EffectiveFields(instance.DocumentTypeId, typesById)
            .Select(field => field.Key);
        // Наследование от базового экземпляра (issue #71): если реквизиты несут "_baseRef", подмешиваем
        // реквизиты базы — документа комплекта ЛИБО записи общих данных (полиморфно, по скоп-близости) —
        // собственные поля переопределяют. Только Requisites; PluginData (per-instance кэш плагинов)
        // не наследуется. Резолв-тайм — ничего не персистим. visited стартует с текущего инстанса.
        GenerationContext ctx;
        var reqRoot = instance.Requisites.RootElement;
        if (reqRoot.ValueKind == JsonValueKind.Object && reqRoot.TryGetProperty("_baseRef", out _))
        {
            var scope = await ScopeChains.LoadAsync(db, instance.DocumentSetId, ct);
            var effReq = await ResolveObjectBaseRefAsync(reqRoot, scope, [instance.Id], ct);
            using var effReqDoc = JsonSerializer.SerializeToDocument(effReq.Data);
            ctx = GenerationContext.FromJson(effReqDoc, instance.PluginData, schemaKeys);
            if (effReq.InvalidCatalogId is { } sourceId)
                ctx.AddSourceDiagnostic(ResolutionDiagnostic.MalformedCatalogData("_baseRef", sourceId));
        }
        else
        {
            ctx = GenerationContext.FromJson(instance.Requisites, instance.PluginData, schemaKeys);
        }

        // Профили уровней (issue #258) — амбиентные данные стройки/раздела/комплекта под ключом
        // data.уровень.{стройка,раздел,комплект}. ДО resolve-refs: вложенные $ref/_baseRef профилей
        // резолвятся тем же проходом ниже.
        await InjectScopeProfilesAsync(ctx, instance.DocumentSetId, types, ct);

        await ResolveContextRefsAsync(ctx, instance.DocumentSetId, entryProvenanceKey, ct, typesById);
        return ctx;
    }

    /// <summary>
    /// Инжектит профили уровней в контекст под ключом «уровень» = { стройка, раздел, комплект } (issue #258).
    /// Read-only: находит объект-профиль (профиль-тип по тэгу × scope контейнера), резолвит его через
    /// <see cref="ResolveEntryByIdAsync"/> (с _baseRef-мержем); отсутствующий уровень → пустой объект
    /// (не отсутствие ключа — чтобы шаблонам было проще). Каскад: доступны все три уровня-предка документа.
    /// </summary>
    private async Task InjectScopeProfilesAsync(GenerationContext ctx, Guid documentSetId,
        IReadOnlyList<DocumentType> types, CancellationToken ct)
    {
        var scope = await ScopeChains.LoadAsync(db, documentSetId, ct);
        var empty = JsonDocument.Parse("{}").RootElement.Clone();

        var profiles = new Dictionary<string, JsonElement>();
        foreach (var (level, tag, key) in LevelProfiles.Levels)
        {
            var containerId = level switch
            {
                CatalogScope.Construction => scope.ConstructionId,
                CatalogScope.Section => scope.SectionId,
                CatalogScope.Set => scope.SetId,
                _ => Guid.Empty,
            };
            var value = empty;
            if (containerId != Guid.Empty && LevelProfiles.ResolveProfileTypeId(types, tag) is { } typeId)
            {
                var profileObj = await db.DomainObjects.AsNoTracking().FirstOrDefaultAsync(
                    o => o.ScopeLevel == level && o.ScopeId == containerId && o.CompositeTypeId == typeId, ct);
                if (profileObj is not null)
                {
                    var resolved = await ResolveEntryByIdAsync(profileObj.Id, scope, [], ct);
                    if (resolved.InvalidCatalogId is { } sourceId)
                        ctx.AddSourceDiagnostic(ResolutionDiagnostic.MalformedCatalogData($"уровень.{key}", sourceId));
                    if (resolved.Data.ValueKind == JsonValueKind.Object)
                        value = resolved.Data;
                }
            }
            profiles[key] = value;
        }
        ctx.SetExternalValue(LevelProfiles.ContextKey, JsonSerializer.SerializeToElement(profiles));
    }

    public Task ResolveContextRefsAsync(GenerationContext ctx, Guid documentSetId, CancellationToken ct = default)
        => ResolveContextRefsAsync(ctx, documentSetId, ctx.QualityReferenceKey, ct);

    private sealed record ReferenceContext(ScopeChain Scope, Lazy<Task<Dictionary<Guid, DocumentType>>> Types,
        string? EntryProvenanceKey)
    {
        public Dictionary<Guid, (ResolvedEntryData Entry, Guid TypeId)> CatalogEntries { get; } = [];
        public string? DocumentSourceKey { get; } = EntryProvenanceKey is { } key && key != RefProvenance.EntryIdKey
            ? RefProvenance.DocumentSourceKey(key) : null;
    }

    private async Task ResolveContextRefsAsync(GenerationContext ctx, Guid documentSetId,
        string? entryProvenanceKey, CancellationToken ct, Dictionary<Guid, DocumentType>? types = null)
    {
        var scope = await ScopeChains.LoadAsync(db, documentSetId, ct);
        var references = new ReferenceContext(scope, new(() => types is not null
            ? Task.FromResult(types)
            : db.DocumentTypes.AsNoTracking().ToDictionaryAsync(t => t.Id, ct)), entryProvenanceKey);
        foreach (var key in ctx.Data.Keys.ToList())
        {
            if (ctx.Data[key] is not JsonElement el) continue;
            ctx.Set(key, await ResolveNode(el, references, refDepth: 0, nodeDepth: 0, allowInstanceRefs: true, ct));
        }
    }

    public async Task ApplyDefaultsAsync(GenerationContext ctx, DocumentView instance, CancellationToken ct = default)
    {
        var allDocTypes = await db.DocumentTypes.AsNoTracking().ToDictionaryAsync(t => t.Id, ct);
        var fields = DocumentTypeSchemaReader.EffectiveFields(instance.DocumentTypeId, allDocTypes);
        foreach (var f in fields)
        {
            if (f.DefaultValue is null) continue;
            if (!SchemaFieldKinds.IsScalar(f.Type)) continue; // complex/array/doc-ref/doc-array/file/image — не трогаем
            if (ctx.Data.ContainsKey(f.Key)) continue; // уже задано инстансом или биндингом — не перезаписываем
            ctx.Set(f.Key, f.DefaultValue.Value);
        }
    }

    /// <summary>
    /// Резолвит enum-поля реквизитов из кода в отображаемое имя перед генерацией (issue #59): в
    /// реквизитах хранится стабильный код EnumType.Values, но в PDF должен попасть человекочитаемый
    /// текст. Scope сознательно ограничен верхнеуровневыми скалярными полями — то же ограничение,
    /// что уже есть у ApplyDefaultsAsync (не резолвит внутрь строк array/complex полей). Толерантно:
    /// код без совпадения в Options остаётся как есть (та же философия, что и везде в резолвере).
    /// </summary>
    public async Task ResolveEnumLabelsAsync(GenerationContext ctx, DocumentView instance, CancellationToken ct = default)
    {
        var allDocTypes = await db.DocumentTypes.AsNoTracking().ToDictionaryAsync(t => t.Id, ct);
        var enumTypesById = await db.EnumTypes.AsNoTracking().ToDictionaryAsync(e => e.Id, ct);
        var fields = DocumentTypeSchemaReader.EffectiveFields(instance.DocumentTypeId, allDocTypes, enumTypesById);
        foreach (var f in fields)
        {
            if (f.Type != "enum" || f.Options is null || f.Options.Count == 0) continue;
            if (!ctx.Data.TryGetValue(f.Key, out var raw)) continue;
            // ctx.Data хранит JsonElement (реквизиты из FromJson) — но допускаем и обычную строку
            // (напр. если значение положено напрямую, не через JSON-парсинг).
            var code = raw switch
            {
                JsonElement el when el.ValueKind == JsonValueKind.String => el.GetString(),
                string s => s,
                _ => null,
            };
            if (code is null) continue;
            var match = f.Options.FirstOrDefault(o => o.Code == code);
            if (match is not null) ctx.Set(f.Key, match.Label);
        }
    }

    /// <summary>
    /// Вычисляет расчётные поля верхнего уровня (issue #368) через <see cref="ComputedFieldResolver"/>:
    /// движок делегирован <see cref="IExpressionEvaluator"/> (Jint), обход и диагностика — в
    /// Application-резолвере. enumTypesById передаём, чтобы формула видела enum-siblings как label.
    /// </summary>
    public async Task ResolveComputedFieldsAsync(GenerationContext ctx, DocumentView instance,
        List<ResolutionDiagnostic> diagnostics, CancellationToken ct = default)
    {
        // Фаза 2 (#370): весь тип-граф — верхний уровень + вложенные составные, каждый в своём скоупе.
        var allDocTypes = await db.DocumentTypes.AsNoTracking().ToDictionaryAsync(t => t.Id, ct);
        ComputedFieldResolver.ResolveTree(ctx, instance.DocumentTypeId, allDocTypes, expressionEvaluator, diagnostics);
    }

    /// <summary>
    /// Единая точка разбора $ref: обходит произвольное JSON-дерево (объекты/массивы на любой
    /// глубине — раньше это были три разошедшиеся копии). <paramref name="refDepth"/> — длина уже
    /// пройденной цепочки ссылок, <paramref name="nodeDepth"/> — вложенность самого JSON (пределы
    /// раздельные, см. константы); <paramref name="allowInstanceRefs"/> — разрешено ли на этом шаге
    /// разворачивать instance-ссылки (становится false внутри уже развёрнутого instance — один
    /// переход по документу, защита от циклов A→B→C).
    /// </summary>
    private async Task<JsonElement> ResolveNode(JsonElement node, ReferenceContext references, int refDepth, int nodeDepth,
        bool allowInstanceRefs, CancellationToken ct)
    {
        if (nodeDepth >= MaxNodeDepth) return MarkIfRef(node);

        switch (node.ValueKind)
        {
            case JsonValueKind.Object when node.TryGetProperty("$ref", out var refTypeProp):
            {
                // Бюджет цепочки исчерпан — ссылку оставляем сырой, но помечаем ПОЧЕМУ: иначе сканер
                // прочтёт её как ссылку на удалённую запись и пошлёт искать то, чего не терялось.
                if (refDepth >= RefReader.MaxReferenceDepth) return MarkDepthLimited(node);
                var refType = refTypeProp.ValueKind == JsonValueKind.String ? refTypeProp.GetString() : null;
                return await ResolveRefObject(node, refType, references, refDepth, nodeDepth, allowInstanceRefs, ct);
            }

            case JsonValueKind.Object:
            {
                var dict = new Dictionary<string, JsonElement>();
                foreach (var prop in node.EnumerateObject())
                    dict[prop.Name] = await ResolveNode(prop.Value, references, refDepth, nodeDepth + 1,
                        allowInstanceRefs, ct);
                return JsonSerializer.SerializeToElement(dict);
            }

            case JsonValueKind.Array:
            {
                var list = new List<JsonElement>();
                foreach (var item in node.EnumerateArray())
                    list.Add(await ResolveNode(item, references, refDepth, nodeDepth + 1, allowInstanceRefs, ct));
                return JsonSerializer.SerializeToElement(list);
            }

            default:
                return node.Clone();
        }
    }

    /// <summary>Пометка «дальше не пошли сами» — только на $ref-узле (остальное не ссылка).</summary>
    private static JsonElement MarkIfRef(JsonElement node)
        => node.ValueKind == JsonValueKind.Object && node.TryGetProperty("$ref", out _)
            ? MarkDepthLimited(node)
            : node.Clone();

    /// <summary>Сырая ссылка + причина отказа (issue #723) — её читает <c>ResolutionScanner</c>.</summary>
    private static JsonElement MarkDepthLimited(JsonElement node)
        => WithMeta(node, RefUnresolved.Key, RefUnresolved.DepthLimit);

    /// <summary>Снимает пометку предела: этот проход до ссылки дошёл, и прежняя причина неверна.</summary>
    private static JsonElement WithoutDepthMark(JsonElement node)
        => node.TryGetProperty(RefUnresolved.Key, out _) ? WithoutMeta(node, RefUnresolved.Key) : node;

    private async Task<JsonElement> ResolveRefObject(JsonElement node, string? refType, ReferenceContext references,
        int refDepth, int nodeDepth, bool allowInstanceRefs, CancellationToken ct)
    {
        // Пометку прошлого прохода снимаем НА ВХОДЕ: генерация и проверка гоняют резолв дважды, и
        // второй проход стартует с нулевой цепочкой. Он может дойти до узла, который первый пометил
        // пределом, — и упереться уже в другое: цель удалена. Донеси пометку до `node.Clone()` в
        // ветках ниже, сканер сказал бы «укоротите цепочку» про запись, которой попросту нет.
        node = WithoutDepthMark(node);
        var scope = references.Scope;

        switch (refType)
        {
            // Запись каталога (с _baseRef-наследованием) → заходим внутрь, её собственные ссылки тоже разворачиваем.
            case "catalog" when CatalogRefs.EntryId(node) is { } entryId:
            {
                var (resolved, typeId) = await ReadCatalogEntryAsync(entryId, references, ct);
                // Внешний снимок показывает сохранившиеся поля карточки. При выпуске ссылка остаётся ошибкой.
                if (resolved.InvalidCatalogId is { } sourceId
                    && (references.EntryProvenanceKey != RefProvenance.EntryIdKey || resolved.Data.ValueKind != JsonValueKind.Object))
                    return WithMeta(WithMeta(node, RefUnresolved.Key, RefUnresolved.InvalidSourceData),
                        RefUnresolved.InvalidCatalogSourceKey, sourceId.ToString());
                if (resolved.Data.ValueKind == JsonValueKind.Undefined) return node.Clone();
                var recursed = await ResolveNode(resolved.Data, references, refDepth + 1, nodeDepth + 1, allowInstanceRefs, ct);
                // Фактический тип записи каталога (issue #344) — для корректного instance-of на подтипах
                // (поле «Организация», запись «Подрядчик»). Application развернёт _typeId в _type.
                var stamped = WithTypeId(recursed, typeId);
                // Чья это карточка (issues #594, #595) — только по явной просьбе внешнего чтения.
                return references.EntryProvenanceKey is { } key
                    ? WithMeta(stamped, key, entryId.ToString())
                    : stamped;
            }

            // Протягивание одного поля из реквизитов другого документа. Значение РАЗВОРАЧИВАЕМ дальше
            // (issue #762): поле type='complex' сплошь и рядом хранит не объект, а ссылку на запись
            // каталога — её кладёт туда пикер, — поэтому без рекурсии $ref:'document' указывал бы на
            // $ref:'catalog' и за один проход оставался сырым. Генерация, предпросмотр и проверка
            // гоняют резолв дважды и потому не замечали; снимок для внешнего чтения — один раз, и
            // MCP-клиент молча получал стаб вместо данных.
            //
            // Раньше здесь было «значение как есть, без рекурсии — сохраняем текущее поведение».
            // Цикл держит тот же бюджет цепочки (refDepth), что и остальные ветки: A→B→A упрётся в
            // MaxReferenceDepth и будет помечен пределом, а не уйдёт в бесконечность.
            case "document" when RefReader.TryDocumentField(node, out var instId, out var fieldKey):
            {
                var refObj = await db.DomainObjects.AsNoTracking()
                    .FirstOrDefaultAsync(o => o.Id == instId && o.ScopeLevel == CatalogScope.Set && o.ScopeId == scope.SetId, ct);
                // Документа нет — это и есть «цель не найдена», сырая ссылка без пометки.
                if (refObj is null) return node.Clone();
                var sourceData = refObj.Data.RootElement;
                if (sourceData.ValueKind != JsonValueKind.Object)
                    return WithMeta(node, RefUnresolved.Key, RefUnresolved.InvalidSourceData);
                // Документ есть, а поля в нём нет: «источник не заполнен», не «запись удалена».
                if (!sourceData.TryGetProperty(fieldKey, out var fieldVal))
                    return WithMeta(node, RefUnresolved.Key, RefUnresolved.SourceFieldEmpty);
                var resolved = await ResolveNode(fieldVal, references, refDepth + 1, nodeDepth + 1,
                    allowInstanceRefs, ct);
                return references.DocumentSourceKey is { } sourceKey
                    ? MarkDocumentSource(resolved, sourceKey, instId.ToString())
                    : resolved;
            }

            // Разворачивание другого документа — один раз (allowInstanceRefs → false внутри).
            case "instance" when allowInstanceRefs && RefReader.TryDocumentInstance(node, out var docInstId):
            {
                var (resolved, kind) = await ResolveDocumentInstanceAsync(docInstId, references, refDepth, nodeDepth, ct);
                if (resolved.ValueKind == JsonValueKind.Undefined)
                    // «Цель вне области» — не «цели нет»: запись жива, и звать человека её искать
                    // было бы враньём (та же идиома, что у предела глубины, issue #723).
                    return kind == InstanceRefTarget.QualityOutOfScope
                        ? WithMeta(node, RefUnresolved.Key, RefUnresolved.QualityOutOfScope)
                        : node.Clone();

                // Провенанс — АДРЕС для повторного чтения (issues #594/#595), и ставится он только
                // документу комплекта: свёртка снимка (RequisiteFolding) по этому адресу заменяет
                // развёрнутый объект стабом «сходи за ним отдельным вызовом», а сходить за
                // документом качества внешнему чтению пока некуда. Пометь мы его — MCP отдавал бы
                // вместо реквизитов сертификата мёртвый указатель, потеряв только что найденные данные.
                if (kind != InstanceRefTarget.SetDocument) return resolved;
                var sourceKey = references.EntryProvenanceKey == RefProvenance.EntryIdKey
                    ? RefProvenance.InstanceIdKey : references.DocumentSourceKey;
                return sourceKey is null ? resolved : WithMeta(resolved, sourceKey, docInstId.ToString());
            }

            // Обрыв цикла (issue #330): instance-ссылка при allowInstanceRefs=false — один документ уже
            // развёрнут, глубже не рекурсируем (цикл A↔B). Отдаём ЧИСТЫЙ стаб (без $ref, но с
            // displayName/instanceId): сырой ссылки не остаётся → сканер не флагает её как «не найдена»,
            // повторный проход (двойной ResolveContextRefsAsync) не разворачивает её лишний раз, а шаблон
            // может показать имя. Не-найденная instance-ссылка (target удалён) сюда НЕ попадает — она в
            // ветке выше уходит в node.Clone() (остаётся $ref → корректно флагается).
            case "instance" when !allowInstanceRefs && RefReader.TryDocumentInstance(node, out _):
                return StripRef(node);

            // Неизвестный $ref (напр. не найденная catalog/document-ссылка) — оставляем как есть (клон).
            default:
                return node.Clone();
        }
    }

    // У массива нет свойств. Помечаем его объекты, в том числе пустые до вычисления полей.
    private static JsonElement MarkDocumentSource(JsonElement value, string key, string documentId) => value.ValueKind switch
    {
        JsonValueKind.Array => JsonSerializer.SerializeToElement(
            value.EnumerateArray().Select(item => MarkDocumentSource(item, key, documentId))),
        JsonValueKind.Object => WithMeta(value, key, documentId),
        _ => value,
    };

    /// <summary>Копия объекта без ключа «$ref» — стаб оборванной-по-циклу ссылки (issue #330):
    /// перестаёт быть ссылкой (не резолвится/не флагается), но сохраняет displayName/instanceId.</summary>
    private static JsonElement StripRef(JsonElement node)
    {
        var dict = new Dictionary<string, JsonElement>();
        foreach (var p in node.EnumerateObject())
            if (p.Name != "$ref")
                dict[p.Name] = p.Value.Clone();
        return JsonSerializer.SerializeToElement(dict);
    }

    /// <summary>Помечает разрешённую ССЫЛКУ сырым <see cref="TypeStamper.TypeIdKey"/> = ФАКТИЧЕСКИЙ тип
    /// записи (issue #344). Chain строит уже Application-<see cref="TypeStamper"/> (резолвер знает лишь
    /// собственный тип объекта — агностичность к схеме полей цела). Только для инлайна ссылок (не для
    /// профилей уровней, которые зовут тот же загрузчик, иначе сырой маркер утёк бы в data.json).</summary>
    private static JsonElement WithTypeId(JsonElement obj, Guid typeId)
        => WithMeta(obj, TypeStamper.TypeIdKey, typeId.ToString());

    /// <summary>Добавляет служебный ключ к развёрнутому объекту, заменяя одноимённый, если он есть.</summary>
    private static JsonElement WithMeta(JsonElement obj, string key, string value)
    {
        if (obj.ValueKind != JsonValueKind.Object) return obj;
        var dict = new Dictionary<string, JsonElement>();
        foreach (var p in obj.EnumerateObject())
            if (p.Name != key) dict[p.Name] = p.Value.Clone();
        dict[key] = JsonSerializer.SerializeToElement(value);
        return JsonSerializer.SerializeToElement(dict);
    }

    /// <summary>Копия объекта без служебного ключа.</summary>
    private static JsonElement WithoutMeta(JsonElement obj, string key)
    {
        if (obj.ValueKind != JsonValueKind.Object) return obj;
        var dict = new Dictionary<string, JsonElement>();
        foreach (var p in obj.EnumerateObject())
            if (p.Name != key) dict[p.Name] = p.Value.Clone();
        return JsonSerializer.SerializeToElement(dict);
    }

    /// <summary>
    /// Загружает DocumentInstance и разворачивает его поля той же единой обработкой, но с
    /// <c>allowInstanceRefs: false</c> — вложенные instance-ссылки дальше не разворачиваются
    /// (защита от циклов), а массивы/таблицы внутри обрабатываются как везде (это чинит баг B).
    ///
    /// <para><b>Каскад доменов (issue #733).</b> <c>$ref:"instance"</c> означает «документ комплекта,
    /// а при промахе — видимый документ качества»: не найдя цель среди документов комплекта, ищем её
    /// среди <c>quality_documents</c>, видимых из скоп-цепочки документа-владельца
    /// (<see cref="ResolveQualityDocumentAsync"/>). Это не запасной путь на случай ошибки, а второй
    /// домен адресации: источник «Документы качества» отдаёт идентификаторы записей библиотеки, и
    /// собранный по подсказкам UI union с <c>doc-ref</c> на типы документов качества иначе не
    /// связывался бы ни при какой настройке — типы у них настоящие <c>DocumentTypes</c>, а
    /// экземпляры живут в другой таблице.</para>
    ///
    /// <para>Порядок каскада — семантика, а не оптимизация: документы комплекта первыми, поэтому
    /// поведение существующих ссылок байт-в-байт прежнее (второй домен опрашивается только при
    /// промахе). Коллизия идентификаторов между доменами исключена — это GUID.</para>
    /// </summary>
    private async Task<(JsonElement Value, InstanceRefTarget Kind)> ResolveDocumentInstanceAsync(
        Guid instanceId, ReferenceContext references, int refDepth, int nodeDepth, CancellationToken ct)
    {
        var obj = await db.DomainObjects.AsNoTracking().Include(o => o.Facet)
            .FirstOrDefaultAsync(o => o.Id == instanceId && o.ScopeLevel == CatalogScope.Set
                                      && o.ScopeId == references.Scope.SetId && o.Facet != null, ct);

        if (obj is null)
            return await ResolveQualityDocumentAsync(instanceId, references, refDepth, nodeDepth, ct);

        var schemaKeys = DocumentTypeSchemaReader.EffectiveFields(obj.CompositeTypeId, await references.Types.Value)
            .Select(field => field.Key);
        var subCtx = GenerationContext.FromJson(obj.Data, obj.Facet!.PluginData, schemaKeys);
        var dict = new Dictionary<string, JsonElement>();
        foreach (var (k, v) in subCtx.Data)
            if (v is JsonElement je)
                dict[k] = await ResolveNode(je, references, refDepth + 1, nodeDepth + 1, allowInstanceRefs: false, ct);

        // Фактический тип развёрнутого документа-ссылки (issue #344) — Application развернёт в _type.
        dict[TypeStamper.TypeIdKey] = JsonSerializer.SerializeToElement(obj.CompositeTypeId.ToString());
        return (JsonSerializer.SerializeToElement(dict), InstanceRefTarget.SetDocument);
    }

    /// <summary>
    /// Второй домен instance-ссылки (issue #733): документ качества из общей библиотеки, видимый из
    /// скоп-цепочки документа-владельца. Разворачивается в реквизиты + <c>displayName</c> + штамп
    /// типа + скан файл-вложением под ключом <see cref="QualityScanKey"/>.
    ///
    /// <para><b>Видимость — та же, что у остальной библиотеки</b> (<c>QualityDocumentsProvider</c>,
    /// guard <c>_baseRef</c>): System либо совпадение по комплекту/разделу/стройке цепочки
    /// (<see cref="ScopeChain.Contains"/>). Документ качества чужой стройки не развернётся, даже
    /// если его идентификатор попал в источник, — видимость библиотеки не глобальна.</para>
    ///
    /// <para>Реквизиты проходят ту же обработку, что у документа комплекта, с
    /// <c>allowInstanceRefs: false</c>: сегодня ссылок внутри них не бывает, но правило обхода
    /// (массивы/таблицы/catalog-ссылки) должно совпадать — иначе один и тот же реквизит
    /// разворачивался бы по-разному в зависимости от домена, из которого пришёл.</para>
    ///
    /// <para>Служебные ключи кладутся ПОСЛЕ реквизитов и перекрывают одноимённые: <c>displayName</c>
    /// и тип — свойства самой записи, а не её реквизитов, и авторитетна здесь запись. Скан
    /// добавляется только когда он есть: у документа без скана ключ отсутствует, и одноимённый
    /// реквизит (если тип его объявляет) остаётся нетронутым — пустое вложение было бы хуже, чем
    /// его отсутствие, шаблон не отличил бы «скана нет» от «скан не загрузился».</para>
    /// </summary>
    private async Task<(JsonElement Value, InstanceRefTarget Kind)> ResolveQualityDocumentAsync(
        Guid id, ReferenceContext references, int refDepth, int nodeDepth, CancellationToken ct)
    {
        var doc = await db.QualityDocuments.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id, ct);
        if (doc is null) return (default, InstanceRefTarget.NotFound);

        // Жив, но не виден отсюда — это ДРУГОЙ отказ, чем «записи нет», и человеку он говорит другое:
        // искать нечего, документ надо поднять выше по оси либо ссылаться на него из своей ветки.
        if (!references.Scope.Contains(doc.Scope, doc.ScopeId)) return (default, InstanceRefTarget.QualityOutOfScope);

        // Реквизиты разворачиваем ЗДЕСЬ (у нас есть база и цепочка областей), а форму собирает общая
        // чистая функция — та же, что у связи материал→документ (issue #736). Иначе один и тот же
        // сертификат попадал бы в контекст двумя разными объектами в зависимости от пути.
        var requisites = new List<KeyValuePair<string, JsonElement>>();
        if (doc.Requisites.RootElement.ValueKind == JsonValueKind.Object)
            foreach (var p in doc.Requisites.RootElement.EnumerateObject())
                requisites.Add(new(p.Name, await ResolveNode(p.Value, references, refDepth + 1, nodeDepth + 1,
                    allowInstanceRefs: false, ct)));

        var shaped = QualityDocShape.Build(requisites, doc.DisplayName, doc.DocumentTypeId,
            doc.ScanBlobPath, doc.ScanFileName, doc.ScanMimeType);

        return (shaped, InstanceRefTarget.QualityDocument);
    }

    /// <inheritdoc cref="QualityDocShape.ScanKey" />
    public const string QualityScanKey = QualityDocShape.ScanKey;

    /// <summary>
    /// Чем оказалась цель instance-ссылки (issue #733). Вызывающему важны все четыре исхода
    /// по-разному: домен решает, ставить ли адрес для повторного чтения, а два вида промаха
    /// требуют от человека противоположных действий («записи нет» против «есть, но не отсюда»).
    /// </summary>
    private enum InstanceRefTarget
    {
        NotFound,
        SetDocument,
        QualityDocument,
        QualityOutOfScope,
    }

    private readonly record struct ResolvedEntryData(JsonElement Data, Guid? InvalidCatalogId = null);

    /// <summary>
    /// Рекурсивно разрешает объект общих данных по id с поддержкой _baseRef: если в data есть
    /// "_baseRef", подтягивает данные базового объекта и выполняет deep-merge (собственные поля
    /// имеют приоритет). Цель может быть того же типа — прокси/роль (issue #89). Guard: база обязана
    /// быть в скоуп-поддереве документа (<paramref name="scope"/>) — вверх по оси/System да, вбок
    /// (другая стройка/раздел/комплект) нет; иначе утечка чужих данных. Цикл — <paramref name="visited"/>.
    /// </summary>
    private async Task<ResolvedEntryData> ResolveEntryByIdAsync(Guid id, ScopeChain scope, HashSet<Guid> visited, CancellationToken ct)
    {
        if (!visited.Add(id))
            return default; // защита от циклических ссылок

        var obj = await db.DomainObjects.AsNoTracking().FirstOrDefaultAsync(o => o.Id == id, ct);
        if (obj is null) return default;

        return await ResolveEntryDataAsync(id, obj.Data.RootElement, scope, visited, ct);
    }

    private async Task<ResolvedEntryData> ResolveEntryDataAsync(Guid id, JsonElement ownData, ScopeChain scope,
        HashSet<Guid> visited, CancellationToken ct)
    {
        if (ownData.ValueKind != JsonValueKind.Object) return new(ownData, id);
        if (!ownData.TryGetProperty("_baseRef", out var baseRefEl) || ParseBaseRef(baseRefEl) is not { } baseId)
            return new(ownData);

        // Scope-guard на цель базы/прокси (issue #89): вне скоуп-поддерева документа — не наследуем.
        var baseObj = await db.DomainObjects.AsNoTracking().FirstOrDefaultAsync(o => o.Id == baseId, ct);
        if (baseObj is null || !scope.Contains(baseObj.ScopeLevel, baseObj.ScopeId))
            return new(ownData);

        var baseData = await ResolveEntryByIdAsync(baseId, scope, visited, ct);
        return MergeInheritedData(ownData, baseData);
    }

    /// <summary>
    /// Наследование от базового объекта (issue #71/#84): данные объекта могут нести "_baseRef" на
    /// ДРУГОЙ объект — документ комплекта ЛИБО запись общих данных (после слияния — единый DomainObject).
    /// Полиморфизм схлопнут: разновидность определяется природой цели (наличие фасеты), а не тегом ссылки.
    /// Guard: цель-документ — тот же комплект (same-set); цель-общие-данные — скоп-поддерево документа
    /// (иначе утечка чужих данных). Собственные поля переопределяют унаследованные (<see cref="MergeBaseObjects"/>).
    /// </summary>
    private async Task<ResolvedEntryData> ResolveObjectBaseRefAsync(
        JsonElement ownData, ScopeChain scope, HashSet<Guid> visited, CancellationToken ct)
    {
        if (ownData.ValueKind != JsonValueKind.Object) return new(ownData);
        if (!ownData.TryGetProperty("_baseRef", out var baseRefEl)) return new(ownData);
        if (ParseBaseRef(baseRefEl) is not { } id) return new(ownData);

        var baseObj = await db.DomainObjects.AsNoTracking().Include(o => o.Facet)
            .FirstOrDefaultAsync(o => o.Id == id, ct);
        if (baseObj is null) return new(ownData);

        ResolvedEntryData baseData;
        if (baseObj.IsDocument)
        {
            if (!visited.Add(id)) return new(ownData); // цикл/самоссылка → без наследования
            if (baseObj.ScopeLevel != CatalogScope.Set || baseObj.ScopeId != scope.SetId) return new(ownData); // same-set guard
            baseData = await ResolveObjectBaseRefAsync(baseObj.Data.RootElement, scope, visited, ct);
        }
        else // запись общих данных
        {
            if (!scope.Contains(baseObj.ScopeLevel, baseObj.ScopeId)) return new(ownData); // scope-subtree guard
            baseData = await ResolveEntryByIdAsync(id, scope, visited, ct); // entry→entry цепочка (guard на всю цепь) + свой visited.Add(id)
        }

        return MergeInheritedData(ownData, baseData);
    }

    private static ResolvedEntryData MergeInheritedData(JsonElement ownData, ResolvedEntryData inherited) =>
        new(inherited.Data.ValueKind == JsonValueKind.Object ? MergeBaseObjects(inherited.Data, ownData) : ownData,
            inherited.InvalidCatalogId);

    /// Разбор "_baseRef": делегирует общему <see cref="BaseRefReader.ParseRef"/> — единое правило
    /// для резолвера и guard'ов удаления (issue #71). Разновидность цели определяется её природой
    /// при резолве (наличие фасеты), поэтому здесь нужен только id — тег kind игнорируется.
    private static Guid? ParseBaseRef(JsonElement el) => BaseRefReader.ParseRef(el);

    /// <summary>
    /// Слияние двух JSON-объектов для _baseRef-наследования: базовые поля первыми, собственные
    /// переопределяют их на верхнем уровне; ключ "_baseRef" исключается. Чистая функция —
    /// общая для наследования любых объектов (issue #71/#84).
    /// </summary>
    private static JsonElement MergeBaseObjects(JsonElement baseData, JsonElement ownData)
    {
        // Делегируем общему BaseRefReader.MergeObjects — единое правило для резолва и flatten копии (#283).
        return BaseRefReader.MergeObjects(baseData, ownData);
    }
}
