using System.Text.Json;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Generation;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using Mediator;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

/// <summary>
/// Регрессионная сетка разбора $ref в EntityResolver + фиксация двух исправленных багов:
/// A — document-ссылка внутри массива; B — catalog-ссылка внутри таблицы подмешанного instance.
/// JSON в тестах — с одинарными кавычками (заменяются на двойные в <see cref="J"/>), чтобы не
/// экранировать кавычки и не конфликтовать с raw-string интерполяцией на }}.
/// </summary>
[Collection("Integration")]
public class EntityResolverTests(IntegrationTestFixture fixture) : IAsyncLifetime
{
    public async Task InitializeAsync() => await fixture.ResetDatabaseAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    private IMediator M(IServiceScope s) => s.ServiceProvider.GetRequiredService<IMediator>();
    private static JsonDocument J(string singleQuoted) => JsonDocument.Parse(singleQuoted.Replace('\'', '"'));
    private readonly Guid _userId = Guid.NewGuid();

    private async Task<Guid> SetupSetAsync()
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var c = await m.Send(new CreateConstructionCommand("Объект", _userId));
        var s = await m.Send(new CreateSectionCommand(c.Id, "Раздел"));
        var set = await m.Send(new CreateDocumentSetCommand(s.Id, "Комплект"));
        return set.Id;
    }

    private async Task<Guid> TypeAsync(DocumentTypeKind kind, string code)
    {
        using var scope = fixture.Services.CreateScope();
        var dt = await M(scope).Send(new CreateDocumentTypeCommand(code, code, kind, null, J("{'fields':[]}")));
        return dt.Id;
    }

    private async Task<Guid> EntryAsync(Guid typeId, string data)
        => await EntryScopedAsync(typeId, data, CatalogScope.System, null);

    private async Task<Guid> EntryScopedAsync(Guid typeId, string data, CatalogScope scope, Guid? scopeId)
    {
        using var s = fixture.Services.CreateScope();
        var e = await M(s).Send(new CreateCommonDataEntryCommand("Запись", typeId, J(data), scope, scopeId));
        return e.Id;
    }

    private async Task<Guid> DocAsync(Guid setId, Guid typeId, string requisites)
    {
        using var scope = fixture.Services.CreateScope();
        var inst = await M(scope).Send(new AddDocumentToSetCommand(setId, typeId));
        await M(scope).Send(new UpdateRequisitesCommand(inst.Id, J(requisites)));
        return inst.Id;
    }

    /// <summary>Перезаписать реквизиты уже созданного документа — нужно, чтобы замкнуть цикл ссылок.</summary>
    private async Task UpdateRequisitesAsync(Guid instanceId, string requisites)
    {
        using var scope = fixture.Services.CreateScope();
        await M(scope).Send(new UpdateRequisitesCommand(instanceId, J(requisites)));
    }

    private async Task<GenerationContext> ResolveAsync(Guid instanceId)
    {
        using var scope = fixture.Services.CreateScope();
        var inst = await M(scope).Send(new GetDocumentInstanceQuery(instanceId));
        var resolver = scope.ServiceProvider.GetRequiredService<IEntityResolver>();
        return await resolver.ResolveAsync(DocumentView.From(inst!));
    }

    private static JsonElement E(GenerationContext ctx, string key) => (JsonElement)ctx.Data[key]!;

    // ── Расчётные поля (issue #368) ──────────────────────────────────────────────

    [Fact]
    public async Task Computed_RootField_EvaluatedIntoContext()
    {
        var setId = await SetupSetAsync();
        var schema = JsonSerializer.SerializeToDocument(new
        {
            fields = new object[]
            {
                new { key = "Кол", type = "number" },
                new { key = "Цена", type = "number" },
                new { key = "Итого", type = "number", computed = true, expression = "get(\"Кол\") * get(\"Цена\")" },
            },
        });
        Guid typeId;
        using (var scope = fixture.Services.CreateScope())
            typeId = (await M(scope).Send(new CreateDocumentTypeCommand(
                "DOC_CALC", "DOC_CALC", DocumentTypeKind.Document, null, schema))).Id;

        var docId = await DocAsync(setId, typeId, "{'Кол':3,'Цена':100}");

        using var s = fixture.Services.CreateScope();
        var inst = await M(s).Send(new GetDocumentInstanceQuery(docId));
        var resolver = s.ServiceProvider.GetRequiredService<IEntityResolver>();
        var view = DocumentView.From(inst!);
        var ctx = await resolver.ResolveAsync(view);
        var diags = new List<ResolutionDiagnostic>();
        await resolver.ResolveComputedFieldsAsync(ctx, view, diags);

        Assert.Empty(diags);
        Assert.Equal(300.0, Convert.ToDouble(ctx.Data["Итого"]));
    }

    [Fact]
    public async Task Computed_KeysWithDifferentCaseSurviveDocumentAndReferenceResolution()
    {
        var setId = await SetupSetAsync();
        using var s = fixture.Services.CreateScope();
        var mediator = M(s);
        using var sourceSchema = JsonDocument.Parse("""
            {"fields":[
              {"key":"Код","type":"string"}, {"key":"код","type":"string"}, {"key":"Марка","type":"string"},
              {"key":"Пара","type":"string","computed":true,"expression":"get('Код') + ' / ' + get('код')"},
              {"key":"Неоднозначный","type":"string","computed":true,"expression":"get('КОД')"},
              {"key":"Маркировка","type":"string","computed":true,"expression":"get('МАРКА')"}
            ]}
            """);
        var source = await mediator.Send(new CreateDocumentTypeCommand(
            "Источник", "SOURCE_CASE_PAIR", DocumentTypeKind.Document, null, sourceSchema));
        var sourceId = await DocAsync(setId, source.Id, "{'Код':'Север','код':'Запас','Марка':'А17'}");
        await mediator.Send(new UpdatePluginDataCommand(sourceId, J("{'код':'Юг','марка':'Б23'}")));
        using var ownerSchema = JsonSerializer.SerializeToDocument(new
        {
            fields = new[] { new { key = "Источник", type = "doc-ref", typeId = source.Id } },
        });
        var owner = await mediator.Send(new CreateDocumentTypeCommand(
            "Владелец", "OWNER_CASE_PAIR", DocumentTypeKind.Document, null, ownerSchema));
        var ownerId = await DocAsync(setId, owner.Id,
            $"{{'Источник':{{'$ref':'instance','instanceId':'{sourceId}'}}}}");

        var resolver = s.ServiceProvider.GetRequiredService<IEntityResolver>();
        var sourceView = DocumentView.From((await mediator.Send(new GetDocumentInstanceQuery(sourceId)))!);
        var ownerView = DocumentView.From((await mediator.Send(new GetDocumentInstanceQuery(ownerId)))!);
        var sourceContext = await resolver.ResolveAsync(sourceView);
        var ownerContext = await resolver.ResolveAsync(ownerView);
        var diagnostics = new List<ResolutionDiagnostic>();
        await resolver.ResolveComputedFieldsAsync(sourceContext, sourceView, diagnostics);
        await resolver.ResolveComputedFieldsAsync(ownerContext, ownerView, diagnostics);

        Assert.Empty(diagnostics);
        Assert.Equal("Север", E(sourceContext, "Код").GetString());
        Assert.Equal("Юг", E(sourceContext, "код").GetString());
        Assert.Equal("Север / Юг", sourceContext.Data["Пара"]);
        Assert.Null(sourceContext.Data["Неоднозначный"]);
        Assert.Equal("Б23", sourceContext.Data["Маркировка"]);
        var resolvedSource = E(ownerContext, "Источник");
        Assert.Equal("Север / Юг", resolvedSource.GetProperty("Пара").GetString());
        Assert.Equal(JsonValueKind.Null, resolvedSource.GetProperty("Неоднозначный").ValueKind);
        Assert.Equal("Б23", resolvedSource.GetProperty("Маркировка").GetString());
    }

    [Fact]
    public async Task Computed_NestedComposite_EvaluatedInOwnScope()
    {
        var setId = await SetupSetAsync();
        // Составной тип «Строка сметы» с расчётным полем Сумма = Кол * Цена (в СВОЁМ скоупе).
        var rowSchema = JsonSerializer.SerializeToDocument(new
        {
            fields = new object[]
            {
                new { key = "Кол", type = "number" },
                new { key = "Цена", type = "number" },
                new { key = "Сумма", type = "number", computed = true, expression = "get(\"Кол\") * get(\"Цена\")" },
            },
        });
        Guid rowTypeId;
        using (var scope = fixture.Services.CreateScope())
            rowTypeId = (await M(scope).Send(new CreateDocumentTypeCommand(
                "СтрокаСметы", "СтрокаСметы", DocumentTypeKind.Composite, null, rowSchema))).Id;

        // Тип документа с complex-полем «Строка» этого составного типа.
        var docSchema = JsonSerializer.SerializeToDocument(new
        {
            fields = new object[] { new { key = "Строка", type = "complex", typeId = rowTypeId.ToString() } },
        });
        Guid docTypeId;
        using (var scope = fixture.Services.CreateScope())
            docTypeId = (await M(scope).Send(new CreateDocumentTypeCommand(
                "СмётаДок", "СмётаДок", DocumentTypeKind.Document, null, docSchema))).Id;

        var docId = await DocAsync(setId, docTypeId, "{'Строка':{'Кол':4,'Цена':25}}");

        using var s = fixture.Services.CreateScope();
        var inst = await M(s).Send(new GetDocumentInstanceQuery(docId));
        var resolver = s.ServiceProvider.GetRequiredService<IEntityResolver>();
        var view = DocumentView.From(inst!);
        var ctx = await resolver.ResolveAsync(view);
        var diags = new List<ResolutionDiagnostic>();
        await resolver.ResolveComputedFieldsAsync(ctx, view, diags);

        Assert.Empty(diags);
        var row = E(ctx, "Строка");
        Assert.Equal(100.0, row.GetProperty("Сумма").GetDouble()); // 4 * 25 вычислено во вложенном объекте
    }

    // ── Регрессия: поведение, которое должно сохраниться ─────────────────────────

    [Fact]
    public async Task Catalog_ScalarRef_Resolved()
    {
        var setId = await SetupSetAsync();
        var docType = await TypeAsync(DocumentTypeKind.Document, "DOC_A");
        var entryType = await TypeAsync(DocumentTypeKind.Composite, "ORG_A");
        var entryId = await EntryAsync(entryType, "{'Наименование':'ООО Ромашка'}");
        var docId = await DocAsync(setId, docType, "{'Орг':{'$ref':'catalog','entryId':'" + entryId + "'}}");

        var ctx = await ResolveAsync(docId);

        Assert.Equal("ООО Ромашка", E(ctx, "Орг").GetProperty("Наименование").GetString());
    }

    [Fact]
    public async Task Catalog_BaseRef_Merged()
    {
        var setId = await SetupSetAsync();
        var docType = await TypeAsync(DocumentTypeKind.Document, "DOC_B");
        var entryType = await TypeAsync(DocumentTypeKind.Composite, "ORG_B");
        var baseId = await EntryAsync(entryType, "{'Город':'Владивосток','Наименование':'База'}");
        var childId = await EntryAsync(entryType, "{'_baseRef':'" + baseId + "','Наименование':'Ромашка'}");
        var docId = await DocAsync(setId, docType, "{'Орг':{'$ref':'catalog','entryId':'" + childId + "'}}");

        var org = E(await ResolveAsync(docId), "Орг");

        Assert.Equal("Владивосток", org.GetProperty("Город").GetString());     // унаследовано
        Assert.Equal("Ромашка", org.GetProperty("Наименование").GetString());  // переопределено
    }

    // ── Базовый экземпляр документа комплекта (issue #71) ────────────────────────

    [Fact]
    public async Task InstanceBaseRef_Merged()
    {
        var setId = await SetupSetAsync();
        var baseType = await TypeAsync(DocumentTypeKind.Document, "DOC_BASE");
        var childType = await TypeAsync(DocumentTypeKind.Document, "DOC_CHILD");
        var baseId = await DocAsync(setId, baseType, "{'Город':'Владивосток','Номер':'B-1'}");
        var childId = await DocAsync(setId, childType,
            "{'_baseRef':{'kind':'instance','id':'" + baseId + "'},'Номер':'C-1'}");

        var ctx = await ResolveAsync(childId);

        Assert.Equal("Владивосток", E(ctx, "Город").GetString()); // унаследовано от базового
        Assert.Equal("C-1", E(ctx, "Номер").GetString());         // собственное переопределяет
        Assert.False(ctx.Data.ContainsKey("_baseRef"));           // служебный ключ не протекает в контекст
    }

    [Fact]
    public async Task InstanceBaseRef_CrossSet_NotMerged()
    {
        var setId = await SetupSetAsync();
        var otherSetId = await SetupSetAsync();
        var type = await TypeAsync(DocumentTypeKind.Document, "DOC_XSET");
        var baseId = await DocAsync(otherSetId, type, "{'Город':'Владивосток'}"); // база в ДРУГОМ комплекте
        var childId = await DocAsync(setId, type,
            "{'_baseRef':{'kind':'instance','id':'" + baseId + "'},'Номер':'C-1'}");

        var ctx = await ResolveAsync(childId);

        Assert.False(ctx.Data.ContainsKey("Город"));      // set-guard: чужой комплект не подмешивается
        Assert.Equal("C-1", E(ctx, "Номер").GetString());
    }

    [Fact]
    public async Task InstanceBaseRef_Cycle_Breaks()
    {
        var setId = await SetupSetAsync();
        var type = await TypeAsync(DocumentTypeKind.Document, "DOC_CYC");
        var aId = await DocAsync(setId, type, "{'Поле':'A'}");
        var bId = await DocAsync(setId, type, "{'_baseRef':{'kind':'instance','id':'" + aId + "'},'Поле':'B'}");
        // Замыкаем цикл: A._baseRef → B, B._baseRef → A.
        using (var scope = fixture.Services.CreateScope())
            await M(scope).Send(new UpdateRequisitesCommand(aId, J("{'_baseRef':{'kind':'instance','id':'" + bId + "'},'Поле':'A'}")));

        var ctx = await ResolveAsync(aId); // не должно зациклиться

        Assert.Equal("A", E(ctx, "Поле").GetString()); // собственное значение, цикл оборван через visited
    }

    [Fact]
    public async Task CatalogEntryBaseRef_Merged()
    {
        var setId = await SetupSetAsync();
        var docType = await TypeAsync(DocumentTypeKind.Document, "DOC_CB");
        var entryType = await TypeAsync(DocumentTypeKind.Composite, "CMP_CB");
        var entryId = await EntryAsync(entryType, "{'Город':'Москва','Орг':'База-СРО'}"); // System scope → в поддереве
        var childId = await DocAsync(setId, docType,
            "{'_baseRef':{'kind':'catalog','id':'" + entryId + "'},'Орг':'Своя'}");

        var ctx = await ResolveAsync(childId);

        Assert.Equal("Москва", E(ctx, "Город").GetString()); // унаследовано из записи общих данных
        Assert.Equal("Своя", E(ctx, "Орг").GetString());     // собственное переопределяет
    }

    [Fact]
    public async Task CatalogEntryBaseRef_OutOfScope_NotMerged()
    {
        var setId = await SetupSetAsync();
        var otherSetId = await SetupSetAsync();
        var docType = await TypeAsync(DocumentTypeKind.Document, "DOC_CBO");
        var entryType = await TypeAsync(DocumentTypeKind.Composite, "CMP_CBO");
        // Запись общих данных, привязанная к ДРУГОМУ комплекту (чужое скоп-поддерево).
        Guid entryId;
        using (var scope = fixture.Services.CreateScope())
        {
            var e = await M(scope).Send(new CreateCommonDataEntryCommand(
                "Чужая", entryType, J("{'Город':'Чужой'}"), CatalogScope.Set, otherSetId));
            entryId = e.Id;
        }
        var childId = await DocAsync(setId, docType,
            "{'_baseRef':{'kind':'catalog','id':'" + entryId + "'},'Номер':'C-1'}");

        var ctx = await ResolveAsync(childId);

        Assert.False(ctx.Data.ContainsKey("Город"));      // scope-subtree guard: чужой комплект не наследуется
        Assert.Equal("C-1", E(ctx, "Номер").GetString());
    }

    [Fact]
    public async Task DocumentRef_TopLevel_Resolved()
    {
        var setId = await SetupSetAsync();
        var docType = await TypeAsync(DocumentTypeKind.Document, "DOC_C");
        var otherId = await DocAsync(setId, docType, "{'Номер':'125'}");
        var docId = await DocAsync(setId, docType,
            "{'НомерАкта':{'$ref':'document','instanceId':'" + otherId + "','fieldKey':'Номер'}}");

        Assert.Equal("125", E(await ResolveAsync(docId), "НомерАкта").GetString());
    }

    [Fact]
    public async Task InstanceRef_Depth1_Resolved_ChainStops()
    {
        var setId = await SetupSetAsync();
        var docType = await TypeAsync(DocumentTypeKind.Document, "DOC_D");
        var cId = await DocAsync(setId, docType, "{'Поле':'C-значение'}");
        var bId = await DocAsync(setId, docType,
            "{'Поле':'B-значение','Вложенный':{'$ref':'instance','instanceId':'" + cId + "'}}");
        var aId = await DocAsync(setId, docType, "{'Док':{'$ref':'instance','instanceId':'" + bId + "'}}");

        var doc = E(await ResolveAsync(aId), "Док");

        Assert.Equal("B-значение", doc.GetProperty("Поле").GetString());
        // Цепочка A→B→C: вложенная instance-ссылка НЕ разворачивается (защита от циклов). Теперь остаётся
        // ЧИСТЫЙ стаб без $ref (issue #330) — не флагается как висячая, id сохранён.
        var vlozh = doc.GetProperty("Вложенный");
        Assert.False(vlozh.TryGetProperty("$ref", out _));
        Assert.Equal(cId.ToString(), vlozh.GetProperty("instanceId").GetString());
    }

    [Fact] // issue #330: цикл документов A↔B. A разворачивает B (один хоп), обратная B→A обрывается СТАБОМ
           // (без $ref) — не сырая ссылка → сканер не флагает «не найдена», генерация не блокируется.
    public async Task InstanceRef_Cycle_ResolvesToStub_NotFlagged()
    {
        var setId = await SetupSetAsync();
        var type = await TypeAsync(DocumentTypeKind.Document, "DOC_CY2");
        var aId = await DocAsync(setId, type, "{'Поле':'A'}");
        var bId = await DocAsync(setId, type, "{'Поле':'B','Назад':{'$ref':'instance','instanceId':'" + aId + "'}}");
        // Замыкаем: A.Ссылка → B, B.Назад → A.
        using (var scope = fixture.Services.CreateScope())
            await M(scope).Send(new UpdateRequisitesCommand(aId, J("{'Поле':'A','Ссылка':{'$ref':'instance','instanceId':'" + bId + "'}}")));

        var ctx = await ResolveAsync(aId);

        var b = E(ctx, "Ссылка");                       // A.Ссылка → B развёрнут
        Assert.Equal("B", b.GetProperty("Поле").GetString());
        var back = b.GetProperty("Назад");              // B.Назад → A: обрыв цикла → стаб без $ref
        Assert.False(back.TryGetProperty("$ref", out _));
        Assert.Equal(aId.ToString(), back.GetProperty("instanceId").GetString());

        var diags = new List<ResolutionDiagnostic>();
        ResolutionScanner.ScanLeftoverRefs(ctx, diags);
        Assert.DoesNotContain(diags, d => d.Path.StartsWith("Ссылка.Назад")); // стаб не флагается
    }

    /// <summary>
    /// Основание блокировки выноса (issue #663): ссылка на поле документа, попавшая в ЗАПИСЬ КАТАЛОГА,
    /// в чужом комплекте не разворачивается — в контекст уходит сырой `$ref`, а оттуда в шаблон.
    ///
    /// Запись каталога переиспользуема по построению: её подключают к любому комплекту. Ссылка внутри
    /// неё резолвится только при `ScopeLevel == Set && ScopeId == scope.SetId` — то есть работает
    /// ровно в том комплекте, где документ живёт, и молча ломается во всех остальных. Поэтому UI
    /// такой вынос запрещает, а не вырезает ссылки тихо: тихое вырезание — потеря данных.
    /// </summary>
    [Fact]
    public async Task CatalogEntry_WithDocumentRef_DoesNotResolveInForeignSet()
    {
        var homeSetId = await SetupSetAsync();
        var docType = await TypeAsync(DocumentTypeKind.Document, "DOC_X663");
        var composite = await TypeAsync(DocumentTypeKind.Composite, "CMP_X663");

        // Документ-источник значения и запись каталога, которая на него ссылается.
        var sourceId = await DocAsync(homeSetId, docType, "{'Номер':'И-77'}");
        var entryId = await EntryAsync(composite,
            "{'НомерОснования':{'$ref':'document','instanceId':'" + sourceId + "','fieldKey':'Номер'}}");

        // В своём комплекте ссылка разворачивается — иначе тест доказывал бы лишь опечатку в данных.
        var home = await DocAsync(homeSetId, docType,
            "{'Основание':{'$ref':'catalog','entryId':'" + entryId + "'}}");
        Assert.Equal("И-77", E(await ResolveAsync(home), "Основание")
            .GetProperty("НомерОснования").GetString());

        // В чужом комплекте та же запись отдаёт СЫРУЮ ссылку: значения нет, а структура уедет в шаблон.
        var foreignSetId = await SetupSetAsync();
        var foreign = await DocAsync(foreignSetId, docType,
            "{'Основание':{'$ref':'catalog','entryId':'" + entryId + "'}}");
        var leaked = E(await ResolveAsync(foreign), "Основание").GetProperty("НомерОснования");

        Assert.Equal(JsonValueKind.Object, leaked.ValueKind);
        Assert.Equal("document", leaked.GetProperty("$ref").GetString());
        Assert.Equal(sourceId.ToString(), leaked.GetProperty("instanceId").GetString());
    }

    // ── Протягивание поля чужого документа: рекурсия и пустой источник (issue #762) ─

    /// <summary>
    /// Поле-источник хранит НЕ объект, а ссылку на запись каталога — так его кладёт пикер. Без
    /// рекурсии за один проход получался бы сырой <c>$ref:'catalog'</c>: генерация гоняет резолв
    /// дважды и потому не замечала, а снимок для внешнего чтения — один раз, и MCP отдавал стаб.
    /// Поэтому проверяем ОДИН проход.
    /// </summary>
    [Fact]
    public async Task DocumentRef_ToFieldHoldingCatalogRef_ResolvedInSinglePass()
    {
        var setId = await SetupSetAsync();
        var docType = await TypeAsync(DocumentTypeKind.Document, "DOC_762A");
        var composite = await TypeAsync(DocumentTypeKind.Composite, "CMP_762A");
        var entryId = await EntryAsync(composite, "{'Наименование':'ООО Подрядчик'}");

        var sourceId = await DocAsync(setId, docType,
            "{'Заказчик':{'$ref':'catalog','entryId':'" + entryId + "'}}");
        var docId = await DocAsync(setId, docType,
            "{'ТотЖеЗаказчик':{'$ref':'document','instanceId':'" + sourceId + "','fieldKey':'Заказчик'}}");

        var value = E(await ResolveAsync(docId), "ТотЖеЗаказчик");

        Assert.False(value.TryGetProperty("$ref", out _));           // ссылка развёрнута, а не скопирована
        Assert.Equal("ООО Подрядчик", value.GetProperty("Наименование").GetString());
    }

    /// <summary>
    /// Документ-источник на месте, а поля в нём нет. Раньше сырая ссылка доходила до сканера как
    /// «целевая запись не найдена или удалена» — человека звали искать пропажу, которой нет.
    /// </summary>
    [Fact]
    public async Task DocumentRef_ToMissingField_MarkedAsEmptySource_NotAsDeleted()
    {
        var setId = await SetupSetAsync();
        var docType = await TypeAsync(DocumentTypeKind.Document, "DOC_762B");
        var sourceId = await DocAsync(setId, docType, "{'Другое':'есть'}");
        var docId = await DocAsync(setId, docType,
            "{'Номер':{'$ref':'document','instanceId':'" + sourceId + "','fieldKey':'Номер'}}");

        var ctx = await ResolveAsync(docId);
        var value = E(ctx, "Номер");
        Assert.Equal(RefUnresolved.SourceFieldEmpty,
            value.GetProperty(RefUnresolved.Key).GetString());

        var diagnostics = new List<ResolutionDiagnostic>();
        ResolutionScanner.ScanLeftoverRefs(ctx, diagnostics);
        var d = Assert.Single(diagnostics);
        Assert.Equal("source-field-empty", d.Code);
        Assert.Equal(DiagnosticSeverity.Warning, d.Severity);   // незаконченная работа, не порча данных
        Assert.Contains("пока не заполнено", d.Message);
        Assert.DoesNotContain("удалена", d.Message);
    }

    /// <summary>Цикл A→B→A по document-ссылкам держит тот же бюджет цепочки, что и остальные ветки:
    /// не виснет и помечается пределом, а не «целью не найдена».</summary>
    [Fact]
    public async Task DocumentRef_Cycle_StopsAtDepthLimit()
    {
        var setId = await SetupSetAsync();
        var docType = await TypeAsync(DocumentTypeKind.Document, "DOC_762C");
        var aId = await DocAsync(setId, docType, "{'Поле':'заглушка'}");
        var bId = await DocAsync(setId, docType,
            "{'Поле':{'$ref':'document','instanceId':'" + aId + "','fieldKey':'Поле'}}");
        await UpdateRequisitesAsync(aId,
            "{'Поле':{'$ref':'document','instanceId':'" + bId + "','fieldKey':'Поле'}}");

        var value = E(await ResolveAsync(aId), "Поле");
        Assert.True(value.TryGetProperty("$ref", out _));
        Assert.Equal(RefUnresolved.DepthLimit, value.GetProperty(RefUnresolved.Key).GetString());
    }

    // ── Исправленные баги ────────────────────────────────────────────────────────

    [Fact] // Баг A
    public async Task DocumentRef_InsideArray_Resolved()
    {
        var setId = await SetupSetAsync();
        var docType = await TypeAsync(DocumentTypeKind.Document, "DOC_E");
        var otherId = await DocAsync(setId, docType, "{'Номер':'125'}");
        var docId = await DocAsync(setId, docType,
            "{'Список':[{'$ref':'document','instanceId':'" + otherId + "','fieldKey':'Номер'}]}");

        var arr = E(await ResolveAsync(docId), "Список");

        Assert.Equal(JsonValueKind.Array, arr.ValueKind);
        Assert.Equal("125", arr[0].GetString()); // раньше оставалось $ref-объектом
    }

    [Fact] // Баг B
    public async Task CatalogRef_InsideTableOfInjectedInstance_Resolved()
    {
        var setId = await SetupSetAsync();
        var docType = await TypeAsync(DocumentTypeKind.Document, "DOC_F");
        var entryType = await TypeAsync(DocumentTypeKind.Composite, "ORG_F");
        var entryId = await EntryAsync(entryType, "{'Наименование':'ООО Ромашка'}");
        var bId = await DocAsync(setId, docType,
            "{'Таблица':[{'Поставщик':{'$ref':'catalog','entryId':'" + entryId + "'}}]}");
        var aId = await DocAsync(setId, docType, "{'Док':{'$ref':'instance','instanceId':'" + bId + "'}}");

        var table = E(await ResolveAsync(aId), "Док").GetProperty("Таблица");

        // раньше catalog-ссылка внутри таблицы подмешанного instance оставалась неразрешённой
        Assert.Equal("ООО Ромашка", table[0].GetProperty("Поставщик").GetProperty("Наименование").GetString());
    }

    // ── Прокси/роль того же типа (issue #89) ─────────────────────────────────────

    [Fact] // Прокси «Подрядчик» → реальная «Ромашка» (тот же тип): документ через $ref catalog получает данные реальной
    public async Task Proxy_SameType_ChainMerged()
    {
        var setId = await SetupSetAsync();
        var docType = await TypeAsync(DocumentTypeKind.Document, "DOC_PX");
        var orgType = await TypeAsync(DocumentTypeKind.Composite, "ORG_PX");
        var realId = await EntryAsync(orgType, "{'Наименование':'ООО Ромашка','ИНН':'123'}");        // реальная орг (System)
        var proxyId = await EntryAsync(orgType, "{'_baseRef':'" + realId + "','Роль':'Подрядчик'}");   // прокси того же типа (System)
        var docId = await DocAsync(setId, docType, "{'Орг':{'$ref':'catalog','entryId':'" + proxyId + "'}}");

        var org = E(await ResolveAsync(docId), "Орг");

        Assert.Equal("ООО Ромашка", org.GetProperty("Наименование").GetString()); // унаследовано от реальной через прокси
        Assert.Equal("123", org.GetProperty("ИНН").GetString());
        Assert.Equal("Подрядчик", org.GetProperty("Роль").GetString());           // собственное поле прокси
    }

    [Fact] // guard-фикс #89: прокси в скоупе, но его _baseRef — на орг ЧУЖОЙ стройки → чужие данные не подмешиваются
    public async Task Proxy_ChainCrossScope_NotMerged()
    {
        var setId = await SetupSetAsync();
        var otherSetId = await SetupSetAsync();  // другой комплект/стройка (SetupSet создаёт свою Construction)
        var docType = await TypeAsync(DocumentTypeKind.Document, "DOC_PXX");
        var orgType = await TypeAsync(DocumentTypeKind.Composite, "ORG_PXX");
        var realOtherId = await EntryScopedAsync(orgType, "{'Наименование':'Чужая орг'}", CatalogScope.Set, otherSetId); // вне скоупа документа
        var proxyId = await EntryAsync(orgType, "{'_baseRef':'" + realOtherId + "','Роль':'Подрядчик'}");                  // прокси видим (System)
        var docId = await DocAsync(setId, docType, "{'Орг':{'$ref':'catalog','entryId':'" + proxyId + "'}}");

        var org = E(await ResolveAsync(docId), "Орг");

        Assert.False(org.TryGetProperty("Наименование", out _)); // scope-guard на цепочке: чужая орг не подмешана
        Assert.Equal("Подрядчик", org.GetProperty("Роль").GetString()); // собственные поля прокси остаются
    }

    // ── Пределы глубины: цепочка ссылок отдельно от вложенности JSON (issue #723) ─

    [Fact] // Живой случай: документ → массив → объект → персона → приказ → организация
    public async Task CatalogRefChain_UnderDeepNesting_ResolvedToLastLink()
    {
        // Раньше счётчик был один на оба измерения, и каждая развёрнутая ссылка съедала ДВЕ единицы:
        // на этой структуре последнее звено обрывалось, а сканер выдавал обрыв за удалённую запись.
        var setId = await SetupSetAsync();
        var docType = await TypeAsync(DocumentTypeKind.Document, "DOC_DEPTH");
        var refType = await TypeAsync(DocumentTypeKind.Composite, "ORG_DEPTH");
        var orgId = await EntryAsync(refType, "{'Наименование':'ООО Ромашка'}");
        var orderId = await EntryAsync(refType, "{'Орг':{'$ref':'catalog','entryId':'" + orgId + "'}}");
        var personId = await EntryAsync(refType, "{'Приказ':{'$ref':'catalog','entryId':'" + orderId + "'}}");
        var docId = await DocAsync(setId, docType,
            "{'Строки':[{'Блок':{'Подписи':[{'$ref':'catalog','entryId':'" + personId + "'}]}}]}");

        var ctx = await ResolveAsync(docId);

        var org = E(ctx, "Строки")[0].GetProperty("Блок").GetProperty("Подписи")[0]
            .GetProperty("Приказ").GetProperty("Орг");
        Assert.Equal("ООО Ромашка", org.GetProperty("Наименование").GetString());
    }

    [Fact] // Предел цепочки обязан срабатывать — и говорить о себе, а не о «удалённой записи»
    public async Task CatalogRefChain_BeyondLimit_LeavesMarkedRef_ReportedAsDepthLimit()
    {
        var setId = await SetupSetAsync();
        var docType = await TypeAsync(DocumentTypeKind.Document, "DOC_DEPTH_MAX");
        var refType = await TypeAsync(DocumentTypeKind.Composite, "ORG_DEPTH_MAX");
        // Цепочка заведомо длиннее предела (8 переходов): последнее звено развернуться не должно.
        var tailId = await EntryAsync(refType, "{'Наименование':'Хвост'}");
        var currentId = tailId;
        for (var i = 0; i < 12; i++)
            currentId = await EntryAsync(refType, "{'След':{'$ref':'catalog','entryId':'" + currentId + "'}}");
        var docId = await DocAsync(setId, docType, "{'Орг':{'$ref':'catalog','entryId':'" + currentId + "'}}");

        var ctx = await ResolveAsync(docId);
        var diagnostics = new List<ResolutionDiagnostic>();
        ResolutionScanner.ScanLeftoverRefs(ctx, diagnostics);

        var d = Assert.Single(diagnostics);
        Assert.Equal("ref-depth-limit", d.Code);
        Assert.DoesNotContain("удалена", d.Message);
        // «Хвост» за пределом — до него не дошли, и это ровно то, о чём сказано в диагностике.
        Assert.DoesNotContain("Хвост", JsonSerializer.Serialize(ctx.Data));
    }

    [Fact] // Пометка предела не должна пережить проход, который до ссылки таки дошёл
    public async Task RefMarkedByLimit_TargetDeleted_SecondPassReportsLeftoverRef()
    {
        // Генерация и проверка гоняют ResolveContextRefsAsync ВТОРЫМ проходом (ссылки из наборов
        // данных), и он стартует с нулевой цепочкой. Дойдя до помеченного узла, резолвер идёт в БД —
        // и если цели там нет, причина уже другая: удаление, а не предел. Иначе подмена диагнозов,
        // против которой затевался #723, просто меняет направление.
        var setId = await SetupSetAsync();
        var docType = await TypeAsync(DocumentTypeKind.Document, "DOC_DEPTH_DEL");
        var refType = await TypeAsync(DocumentTypeKind.Composite, "ORG_DEPTH_DEL");
        // Последнее звено указывает в никуда и стоит ровно за пределом первого прохода.
        var currentId = await EntryAsync(refType, "{'След':{'$ref':'catalog','entryId':'" + Guid.NewGuid() + "'}}");
        for (var i = 0; i < 7; i++)
            currentId = await EntryAsync(refType, "{'След':{'$ref':'catalog','entryId':'" + currentId + "'}}");
        var docId = await DocAsync(setId, docType, "{'Орг':{'$ref':'catalog','entryId':'" + currentId + "'}}");

        var ctx = await ResolveAsync(docId);
        using (var scope = fixture.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IEntityResolver>()
                .ResolveContextRefsAsync(ctx, setId);

        var diagnostics = new List<ResolutionDiagnostic>();
        ResolutionScanner.ScanLeftoverRefs(ctx, diagnostics);

        var d = Assert.Single(diagnostics);
        Assert.Equal("leftover-ref", d.Code);
        Assert.Contains("не найдена или удалена", d.Message);
    }
}
