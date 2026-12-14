using System.Security.Claims;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Generation;
using BHS.CRG.Application.Jobs;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Domain.Jobs;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Infrastructure.Recognition;
using BHS.CRG.Modules;
using Mediator;

namespace BHS.CRG.Api.Endpoints.QualityDocs;

public static class QualityDocEndpoints
{
    public static void MapQualityDocEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/quality-docs").RequireAuthorization();

        // Всё, что меняет библиотеку и связи или тратит внешний движок, — под правом (задача A3,
        // issue #1074). До раскрытия «читать всё» эти адреса закрывали одни ворота модуля, и право
        // id.quality.edit значилось в редакторе ролей, не открывая ни одной двери. С раскрытием
        // ворота модуля проходит и «Руководитель», у которого в модуле одно чтение, — правка
        // библиотеки досталась бы ему даром.
        //
        // Группой, а не пометкой на каждом адресе: адресов одиннадцать, и двенадцатый забудут.
        // Сюда же — подбор связей и веб-поиск: тело у них запрос, но зовут их только из окна
        // привязки, а привязать без этого права нельзя; поиск к тому же ходит во внешнюю службу.
        var edit = app.MapGroup("/api/quality-docs")
            .RequireAuthorization(AppPolicies.Permission("id.quality.edit"));

        // ── Библиотека ──────────────────────────────────────────────────────────
        g.MapGet("/", async (string? scope, Guid? scopeId, string? search, IMediator m) =>
        {
            CatalogScope? s = scope is not null && Enum.TryParse<CatalogScope>(scope, true, out var v) ? v : null;
            var items = await m.Send(new ListQualityDocumentsQuery(s, scopeId, search));
            return Results.Ok(items.Select(ToDto));
        });

        g.MapGet("/{id:guid}", async (Guid id, IMediator m) =>
        {
            var doc = await m.Send(new GetQualityDocumentQuery(id));
            return doc is null ? Results.NotFound() : Results.Ok(ToDto(doc));
        });

        g.MapGet("/materials/{documentId:guid}", async (Guid documentId, IMediator m, ClaimsPrincipal user,
            IRequestDataAccessResolver accessResolver, IGenerationContextBuilder builder, CancellationToken ct) =>
        {
            var document = await m.Send(new GetDocumentInstanceQuery(documentId), ct);
            if (document is null) return Results.NotFound();
            var access = await accessResolver.ForAsync(user, ct);
            return Results.Ok(await builder.ListQualityMaterialsAsync(DocumentView.From(document), access,
                access.Allows(CorePermissions.DataSetsRead), ct));
        }).RequireAuthorization(AppPolicies.Permission("id.document.read"));

        // 409 на занятое имя (issue #588): в области имена документов различаются, иначе выбор из
        // списка становится выбором вслепую.
        edit.MapPost("/", async (CreateReq req, IMediator m) =>
        {
            try
            {
                var doc = await m.Send(new CreateQualityDocumentCommand(
                    req.DocumentTypeId, req.DisplayName, ToDoc(req.Requisites),
                    ParseScope(req.Scope), req.ScopeId, ParseSource(req.Source),
                    req.ScanBlobPath, req.ScanFileName, req.ScanMimeType));
                return Results.Ok(ToDto(doc));
            }
            catch (ConflictException ex) { return Results.Conflict(new { error = ex.Message }); }
        });

        edit.MapPut("/{id:guid}", async (Guid id, UpdateReq req, IMediator m) =>
        {
            try
            {
                return Results.Ok(ToDto(await m.Send(
                    new UpdateQualityDocumentCommand(id, req.DocumentTypeId, req.DisplayName, ToDoc(req.Requisites)))));
            }
            catch (ConflictException ex) { return Results.Conflict(new { error = ex.Message }); }
        });

        edit.MapPut("/{id:guid}/scan", async (Guid id, ScanReq req, IMediator m)
            => Results.Ok(ToDto(await m.Send(new SetQualityDocScanCommand(id, req.ScanBlobPath, req.ScanFileName, req.ScanMimeType)))));

        edit.MapDelete("/{id:guid}", async (Guid id, IMediator m) =>
        {
            await m.Send(new DeleteQualityDocumentCommand(id));
            return Results.NoContent();
        });

        // ── Распознавание скана (vision-LLM) ─────────────────────────────────────
        // PromptKind — необязательный выбор промпта: "titleblock" — под штамп чертежа/документа
        // по ГОСТ Р 21.101-2020 (см. PDF-наборы данных), иначе — общий (сертификат/декларация).
        // CancellationToken принимаем и прокидываем в MediatR НЕ для порядка: без него токен в
        // обработчике равен default, и любая проверка «пользователь ушёл» там мертва — а
        // распознавание идёт минутами, то есть уйти успевают (issue #797).
        edit.MapPost("/recognize", async (RecognizeReq req, IMediator m, System.Security.Claims.ClaimsPrincipal user, CancellationToken ct) =>
        {
            var fields = (req.Fields ?? []).Select(f => new RecognitionField(f.Path, f.Title, f.Type, f.Options)).ToList();
            var uidStr = user.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? user.FindFirst("sub")?.Value;
            Guid? userId = Guid.TryParse(uidStr, out var uid) ? uid : null;
            Func<IReadOnlyList<RecognitionField>, string>? promptBuilder = req.PromptKind switch
            {
                "titleblock" => RecognitionShared.BuildTitleBlockPrompt,
                _ => null,
            };
            try
            {
                var res = await m.Send(new RecognizeDocumentCommand(
                    req.BlobPath, req.MimeType, fields, userId, Notify: !(req.Silent ?? false), promptBuilder), ct);
                return Results.Ok(new { values = res.Values, pageCount = res.PageCount });
            }
            // Текст отказа движка доходит до человека дословно — и это решение, а не недосмотр:
            // см. EngineRefusal (issue #1050). Названная форма отличает его от чужого сообщения,
            // которое здесь было бы утечкой, и связывает с проверкой, эту разницу стерегущей.
            catch (RecognitionLimitException ex)
            {
                return Results.Json(
                    new { error = EngineRefusal.TextOf(ex), limit = true, retryAfter = ex.RetryAfterSeconds },
                    statusCode: 429);
            }
            catch (RecognitionUnavailableException ex)
            {
                return Results.Json(new { error = EngineRefusal.TextOf(ex) }, statusCode: 503);
            }
        });

        // ── Связи материал → документ ───────────────────────────────────────────
        // scope НЕОБЯЗАТЕЛЕН (issue #554): без него — связки всех областей, для экрана контроля.
        g.MapGet("/links", async (string? scope, Guid? scopeId, IMediator m) =>
        {
            var links = await m.Send(new ListMaterialLinksQuery(scope is null ? null : ParseScope(scope), scopeId));
            return Results.Ok(links.Select(l => new
            {
                l.Id, Scope = l.Scope.ToString(), l.ScopeId, l.MaterialKey, l.MaterialLabel,
                l.QualityDocumentId, l.QualityDocumentName, l.QualityDocumentType, l.CreatedAt, l.UpdatedAt,
            }));
        });

        // ── Сверка «реестр материалов ↔ карта качества» по комплекту (issue #589) ──────────────
        // Запуск — ФОНОВОЙ задачей (issue #628): прогон резолвит каждый документ комплекта с чтением
        // наборов данных, и на тридцати-пятидесяти документах это минуты. Синхронного вызова у сверки
        // нет намеренно: он упирался бы в таймаут ровно на тех комплектах, ради которых сверку и делали.
        //
        // ⚠️ Под правом на КОМПЛЕКТ, а не на библиотеку (ревью PR #1251): сверка библиотеку не
        // меняет — она проверяет комплект перед выпуском и переписывает его отчёт. Под
        // id.quality.edit проверить комплект мог бы только тот, кому дано править сертификаты, а
        // отчёт (GET ниже) при этом читал бы всякий — и видел бы вечное «сверка не выполнялась».
        g.MapPost("/audit/{setId:guid}", async (
            Guid setId, IMediator m, IJobService jobs, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var set = await m.Send(new GetDocumentSetQuery(setId), ct);
            if (set is null) return Results.NotFound();

            // Второй прогон того же комплекта считал бы то же самое и переписывал бы тот же отчёт —
            // двойная работа с непредсказуемым победителем.
            var userId = UserId(user);
            if (await jobs.HasActiveForTargetAsync(userId, setId, ct))
                return Results.Conflict(new { error = "По этому комплекту уже выполняется задача." });

            var jobId = await jobs.EnqueueAsync(JobKind.AuditQualityLinks, userId, setId,
                $"Сверка качества: «{set.Name}»", null, ct);
            return Results.Accepted("/api/jobs/active", new { jobId });
        }).RequireAuthorization(AppPolicies.Permission("id.document.edit"));

        // Отчёт последнего прогона. 404 — сверку ещё не запускали; пустой отчёт вместо этого
        // утверждал бы, что проверено и чисто. Дата прогона идёт в ответе: отчёт верен на неё, а с
        // правкой данных устаревает молча.
        g.MapGet("/audit/{setId:guid}", async (Guid setId, IMediator m, CancellationToken ct) =>
        {
            var report = await m.Send(new GetQualityAuditQuery(setId), ct);
            return report is null
                ? Results.NotFound(new { error = "Сверка по этому комплекту ещё не выполнялась." })
                : Results.Ok(report);
        });

        edit.MapPost("/links", async (SetLinksReq req, IMediator m) =>
        {
            // Материалы приходят парами «ключ + имя»; имя необязательно (перепривязка идёт без него).
            // Пустой список — ОШИБКА, а не «привязали ноль»: контракт сменился с materialKeys на
            // materials, и клиент из старого кеша прислал бы прежнюю форму, получил 200 и решил, что
            // привязка прошла. Молчаливый ноль в этой подсистеме уже испортил данные (#552).
            if (req.Materials is not { Length: > 0 })
                return Results.BadRequest(new { error = "Не переданы материалы для привязки (поле materials)." });

            var materials = req.Materials.Select(x => new MaterialLinkInput(x.Key, x.Label)).ToList();
            var n = await m.Send(new SetMaterialLinksCommand(ParseScope(req.Scope), req.ScopeId, materials, req.QualityDocumentId));
            return Results.Ok(new { linked = n });
        });

        // POST, а не DELETE с телом: тело у DELETE в клиентах и прокси ненадёжно. Симметрично POST /links.
        edit.MapPost("/links/delete", async (RemoveLinksReq req, IMediator m) =>
        {
            if (req.Ids is not { Length: > 0 })
                return Results.BadRequest(new { error = "Не переданы связи для разрыва (поле ids)." });
            var n = await m.Send(new RemoveMaterialLinksCommand(req.Ids));
            return Results.Ok(new { removed = n });
        });

        edit.MapDelete("/links/{id:guid}", async (Guid id, IMediator m) =>
        {
            await m.Send(new RemoveMaterialLinkCommand(id));
            return Results.NoContent();
        });

        // ── Веб-поиск документов (ФГИС → производитель → веб) ─────────────────────
        edit.MapPost("/search", async (SearchReq req, IMediator m, CancellationToken ct) =>
        {
            // Токен нужен по существу: поиск раскрывает найденные страницы по одной, и без него
            // брошенный запрос дочитывал бы их все впустую.
            try { return Results.Ok(await m.Send(new SearchQualityDocsQuery(req.Query), ct)); }
            catch (SearchUnavailableException ex) { return Results.Json(new { error = EngineRefusal.TextOf(ex) }, statusCode: 503); }
        });

        edit.MapPost("/import-url", async (ImportUrlReq req, IMediator m) =>
        {
            try
            {
                var doc = await m.Send(new ImportQualityDocFromUrlCommand(req.Url, req.Title, req.DocumentTypeId, ParseScope(req.Scope), req.ScopeId));
                return Results.Ok(ToDto(doc));
            }
            catch (SearchUnavailableException ex) { return Results.Json(new { error = EngineRefusal.TextOf(ex) }, statusCode: 503); }
        });

        // ── Предложение связей по сходству наименований ──────────────────────────
        edit.MapPost("/suggest", async (SuggestReq req, IMediator m) =>
        {
            var mats = (req.Materials ?? []).Select(x => new SuggestMaterial(x.Key, x.Name)).ToList();
            var s = await m.Send(new SuggestLinksQuery(req.SetId, mats));
            return Results.Ok(s);
        });
    }

    private static Guid UserId(ClaimsPrincipal user)
        => Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.FindFirstValue("sub")!);

    private static CatalogScope ParseScope(string? s)
        => s is not null && Enum.TryParse<CatalogScope>(s, true, out var v) ? v : CatalogScope.System;

    private static QualityDocSource ParseSource(string? s)
        => s is not null && Enum.TryParse<QualityDocSource>(s, true, out var v) ? v : QualityDocSource.Manual;

    private static JsonDocument ToDoc(JsonElement el) => JsonDocument.Parse(el.GetRawText());

    private static object ToDto(QualityDocument d) => new
    {
        d.Id,
        d.DocumentTypeId,
        d.DisplayName,
        Requisites = d.Requisites.RootElement,
        d.ScanBlobPath,
        d.ScanFileName,
        d.ScanMimeType,
        Source = d.Source.ToString(),
        Scope = d.Scope.ToString(),
        d.ScopeId,
        d.CreatedAt,
        d.UpdatedAt,
    };

    private record CreateReq(Guid DocumentTypeId, string DisplayName, JsonElement Requisites,
        string Scope, Guid? ScopeId, string? Source, string? ScanBlobPath, string? ScanFileName, string? ScanMimeType);
    private record UpdateReq(Guid DocumentTypeId, string DisplayName, JsonElement Requisites);
    private record ScanReq(string? ScanBlobPath, string? ScanFileName, string? ScanMimeType);
    private record SetLinksReq(string Scope, Guid? ScopeId, MaterialReq[]? Materials, Guid QualityDocumentId);
    /// <summary>Ключ идентичности материала и, если есть под рукой, человеческое имя (issue #554).</summary>
    private record MaterialReq(string Key, string? Label);
    private record RemoveLinksReq(Guid[]? Ids);
    private record RecognizeReq(string BlobPath, string MimeType, RecognizeFieldReq[]? Fields, bool? Silent, string? PromptKind);
    private record RecognizeFieldReq(string Path, string Title, string Type, string[]? Options);
    private record SuggestReq(Guid SetId, SuggestMaterialReq[]? Materials);
    private record SuggestMaterialReq(string Key, string Name);
    private record SearchReq(string Query);
    private record ImportUrlReq(string Url, string Title, Guid DocumentTypeId, string Scope, Guid? ScopeId);
}
