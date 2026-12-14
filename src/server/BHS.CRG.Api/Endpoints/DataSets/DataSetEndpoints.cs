using BHS.CRG.Api.Auth;
using BHS.CRG.Modules;
using System.Security.Claims;
using System.Text.Json;
using BHS.CRG.Application.DataSets;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Application.Jobs;
using BHS.CRG.Domain.Jobs;

using BHS.CRG.Api.Endpoints.Common;

namespace BHS.CRG.Api.Endpoints.DataSets;

public static class DataSetEndpoints
{
    public static void MapDataSetEndpoints(this IEndpointRouteBuilder app)
    {
        var read = app.MapGroup("/api/datasets").RequireAuthorization(AppPolicies.Permission(CorePermissions.DataSetsRead));

        var write = app.MapGroup("/api/datasets")
            .RequireAuthorization(AppPolicies.Permission(CorePermissions.DataSetsEdit));

        // ── Файлы ──────────────────────────────────────────────────────────────

        // ⚠️ Параметр доступа (ТЗ CORE-24.1, issue #965) стоит в каждом адресе, который читает СТРОКИ:
        // предпросмотр, выгрузка, списки с живым счётчиком, автомаппинг, создание системного
        // источника. Берётся у того, кто открыл, и доходит до поставщика — «в правах открывшего»
        // означает именно это, а не «под правами приложения».
        read.MapGet("/files", async (string? scope, Guid? scopeId, bool? includeInherited,
            ClaimsPrincipal user, IRequestDataAccessResolver access, IDataSetService svc, CancellationToken ct) =>
            Results.Ok(await svc.ListFilesAsync(scope, scopeId, includeInherited == true,
                await access.ForAsync(user, ct), ct)));

        read.MapGet("/available", async (Guid setId,
            ClaimsPrincipal user, IRequestDataAccessResolver access, IDataSetService svc, CancellationToken ct) =>
            Results.Ok(await svc.ListAvailableFilesAsync(setId, await access.ForAsync(user, ct), ct)));

        write.MapPost("/files", async (HttpRequest request, IDataSetService svc, CancellationToken ct) =>
        {
            if (!request.HasFormContentType)
                return Results.BadRequest(new { error = "Ожидается multipart/form-data" });

            var form = await request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            if (file == null) return Results.BadRequest(new { error = "Файл не указан" });
            // Проверки размера тут не было вовсе, а файл читается ЦЕЛИКОМ в память (ReadBytesAsync).
            if (UploadLimits.Exceeded(file, UploadLimits.DataSetFile) is { } tooLarge) return tooLarge;

            var input = new UploadFileInput(
                await ReadBytesAsync(file, ct), file.FileName, file.ContentType,
                form["name"].FirstOrDefault(), form["scope"].ToString(), form["scopeId"].ToString());

            return Results.Ok(await svc.UploadFileAsync(input, ct));
        }).DisableAntiforgery();

        // Системный набор (issue #580): файла нет — обычный JSON вместо multipart.
        write.MapPost("/files/system", async (CreateSystemFileInput input, IDataSetService svc, CancellationToken ct) =>
            Results.Ok(await svc.CreateSystemFileAsync(input, ct)));

        // Что система готова консолидировать на этом уровне — ДО создания набора (issue #606):
        // пусто ⇒ предлагать системный набор здесь незачем.
        read.MapGet("/system-candidates", async (string scope, Guid? scopeId,
            ClaimsPrincipal user, IRequestDataAccessResolver access, IDataSetService svc, CancellationToken ct) =>
            Results.Ok(await svc.ListSystemCandidatesAsync(scope, scopeId, await access.ForAsync(user, ct), ct)));

        write.MapPut("/files/{id:guid}", async (Guid id, HttpRequest request, IDataSetService svc, CancellationToken ct) =>
        {
            if (!request.HasFormContentType)
                return Results.BadRequest(new { error = "Ожидается multipart/form-data" });

            var form = await request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            if (file == null) return Results.BadRequest(new { error = "Файл не указан" });
            if (UploadLimits.Exceeded(file, UploadLimits.DataSetFile) is { } tooLarge) return tooLarge;

            var input = new ReplaceFileInput(
                await ReadBytesAsync(file, ct), file.FileName, file.ContentType, form["name"].FirstOrDefault());

            var result = await svc.ReplaceFileAsync(id, input, ct);
            return result is null ? Results.NotFound() : Results.Ok(result);
        }).DisableAntiforgery();

        read.MapGet("/files/{id:guid}/download", async (Guid id, IDataSetService svc, CancellationToken ct) =>
        {
            var dl = await svc.DownloadFileAsync(id, ct);
            return dl is null ? Results.NotFound() : Results.File(dl.Stream, dl.ContentType, dl.FileName);
        });

        write.MapDelete("/files/{id:guid}", async (Guid id, IDataSetService svc, CancellationToken ct) =>
            await svc.DeleteFileAsync(id, ct) ? Results.NoContent() : Results.NotFound());

        // ── Источники ──────────────────────────────────────────────────────────

        read.MapGet("/files/{fileId:guid}/sources", async (Guid fileId,
            ClaimsPrincipal user, IRequestDataAccessResolver access, IDataSetService svc, CancellationToken ct) =>
            Results.Ok(await svc.ListSourcesAsync(fileId, await access.ForAsync(user, ct), ct)));

        // Кандидаты на источник в сыром файле (листы/массивы/«весь файл») — без персиста, для
        // подсказок в диалоге создания источника. Пусто для XML (строится вручную builder'ом).
        read.MapGet("/files/{fileId:guid}/source-candidates", async (Guid fileId,
            ClaimsPrincipal user, IRequestDataAccessResolver access, IDataSetService svc, CancellationToken ct) =>
        {
            var candidates = await svc.DetectSourceCandidatesAsync(fileId, await access.ForAsync(user, ct), ct);
            return Results.Ok(candidates.Select(c => new
            {
                name = c.Name,
                sheetOrPath = c.SheetOrPath,
                columns = c.Columns.Select(col => col.Name).ToList(),
                rowCount = c.RowCount,
                firstPageIndex = c.FirstPageIndex, // задан → таблица требует распознавания (issue #385)
                // Оговорка к данным (issue #626) сюда не доезжала: проекция перечисляет поля вручную,
                // и добавленное в DataSetSourceInfo молча терялось — UI рисовал «с оговоркой» по
                // полю, которого в ответе не было. Счётчик уже созданных источников (issue #717)
                // ушёл бы тем же путём.
                warning = c.Warning,
                existingCount = c.ExistingCount,
            }));
        });

        read.MapGet("/sources/{sourceId:guid}/preview", async (
            Guid sourceId, int maxRows,
            ClaimsPrincipal user, IRequestDataAccessResolver access, IDataSetService svc, CancellationToken ct) =>
        {
            var preview = await svc.PreviewSourceAsync(sourceId, maxRows, await access.ForAsync(user, ct), ct);
            return preview is null ? Results.NotFound() : Results.Ok(preview);
        });

        // Выгрузка ВСЕХ строк источника (после обработки) в CSV/XLS/XLSX. format=xlsx по умолчанию.
        read.MapGet("/sources/{sourceId:guid}/export", async (
            Guid sourceId, string? format,
            ClaimsPrincipal user, IRequestDataAccessResolver access, IDataSetService svc, CancellationToken ct) =>
        {
            var result = await svc.ExportSourceAsync(sourceId, format, await access.ForAsync(user, ct), ct);
            return result is null ? Results.NotFound() : Results.File(result.Content, result.ContentType, result.FileName);
        });

        read.MapPost("/sources/{sourceId:guid}/auto-map", async (
            Guid sourceId, AutoMapRequest req,
            ClaimsPrincipal user, IRequestDataAccessResolver access, IDataSetService svc, CancellationToken ct) =>
        {
            var fields = req.Fields.Select(f => new FieldInfo(f.Key, f.Title)).ToList();
            var mapping = await svc.AutoMapAsync(sourceId, fields, await access.ForAsync(user, ct), ct);
            return mapping is null ? Results.NotFound() : Results.Ok(new { mapping });
        });

        read.MapGet("/files/{fileId:guid}/zip-xml-entries", async (Guid fileId, IDataSetService svc, CancellationToken ct) =>
            Results.Ok(await svc.ListZipXmlEntriesAsync(fileId, ct)));

        // Предпросмотр XPath/JSONPath-выражения в builder'е — без сохранения источника.
        read.MapPost("/files/{fileId:guid}/expression-preview", async (
            Guid fileId, ExpressionPreviewRequest req, IDataSetService svc, CancellationToken ct) =>
        {
            try { return Results.Ok(await svc.PreviewExpressionAsync(fileId, req.RowSelector, req.Expr, ct)); }
            catch (InvalidRequestException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });

        // Ручное создание/редактирование/удаление источника — единственный способ для XML
        // (авто-детект по top-level элементам не используется, см. XmlDataSetParser) и
        // дополнительный способ для JSON (в дополнение к авто-детекту top-level узлов).
        write.MapPost("/files/{fileId:guid}/sources", async (
            Guid fileId, SourceRequest req,
            ClaimsPrincipal user, IRequestDataAccessResolver access, IDataSetService svc, CancellationToken ct) =>
        {
            try
            {
                var input = new CreateSourceInput(req.Name, req.SheetOrPath, req.ColumnExpressions);
                return Results.Ok(await svc.CreateSourceAsync(fileId, input, await access.ForAsync(user, ct), ct));
            }
            catch (InvalidRequestException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });

        // Правка извлечения собрана по копии источника на странице — называет его версию (issue #1141).
        write.MapPut("/sources/{sourceId:guid}", async (
            Guid sourceId, SourceRequest req, IDataSetService svc, CancellationToken ct) =>
        {
            if (SourceIfMatch.Refuse(req.IfMatch, "Источник не сохранён") is { } refused) return refused;
            try
            {
                var input = new UpdateSourceInput(req.Name, req.SheetOrPath, req.ColumnExpressions, req.IfMatch);
                var result = await svc.UpdateSourceAsync(sourceId, input, ct);
                return result is null ? Results.NotFound() : Results.Ok(result);
            }
            catch (InvalidRequestException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });

        // Лёгкое переименование источника (issue #43) — только имя, без extraction/кэша; для любого
        // источника, включая PDF-проекции (у них полный PUT /sources/{id} неприменим).
        write.MapPut("/sources/{sourceId:guid}/name", async (
            Guid sourceId, RenameSourceRequest req, IDataSetService svc, CancellationToken ct) =>
        {
            try
            {
                var result = await svc.RenameSourceAsync(sourceId, req.Name, ct);
                return result is null ? Results.NotFound() : Results.Ok(result);
            }
            catch (InvalidRequestException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });

        write.MapDelete("/sources/{sourceId:guid}", async (Guid sourceId, IDataSetService svc, CancellationToken ct) =>
        {
            try { return await svc.DeleteSourceAsync(sourceId, ct) ? Results.NoContent() : Results.NotFound(); }
            catch (ConflictException ex) { return Results.Conflict(ex.Message); }
        });

        // Копия источника — доступна для источников любого формата (не только с ручным builder'ом).
        // Тело необязательно: имя задаёт диалог, без него сервер берёт ближайшее свободное (issue #717).
        write.MapPost("/sources/{sourceId:guid}/duplicate", async (
            Guid sourceId, DuplicateSourceRequest? req, IDataSetService svc, CancellationToken ct) =>
        {
            var result = await svc.DuplicateSourceAsync(sourceId, req?.Name, ct);
            return result is null ? Results.NotFound() : Results.Ok(result);
        });

        // Материализация источника в тип (issue #19): typeId + маппинг колонок → поля типа. typeId=null снимает.
        // Настройка замещается целиком, поэтому запрос называет версию материализации (issue #1141).
        write.MapPut("/sources/{sourceId:guid}/materialization", async (
            Guid sourceId, MaterializationRequest req, IDataSetService svc, CancellationToken ct) =>
        {
            if (SourceIfMatch.Refuse(req.IfMatch, "Материализация не сохранена") is { } refused) return refused;
            var result = await svc.SetMaterializationAsync(
                sourceId, req.TypeId, req.Mapping, req.Discriminator, req.ByIdColumn, ct, req.IfMatch);
            return result is null ? Results.NotFound() : Results.Ok(result);
        });

        // Предпросмотр материализации: строки источника → объекты формы типа (без резолва каталога).
        // Live-превью материализации (issue #294): принимает текущие (несохранённые) typeId+mapping из диалога.
        read.MapPost("/sources/{sourceId:guid}/materialization/preview", async (
            Guid sourceId, MaterializePreviewRequest req,
            ClaimsPrincipal user, IRequestDataAccessResolver access, IDataSetService svc, CancellationToken ct) =>
        {
            var result = await svc.MaterializePreviewAsync(
                sourceId, req.MaxRows ?? 50, req.TypeId, req.Mapping, req.Discriminator, req.ByIdColumn,
                await access.ForAsync(user, ct), ct);
            return result is null ? Results.NotFound() : Results.Ok(result);
        });

        // PDF — Extraction через распознавание (vision-LLM), не XPath/JSONPath-builder.
        // Выбор профиля препроцессинга PDF-набора. ГОСТ (issue #38): ставит профиль на набор,
        // источников не создаёт (null → 204); «Счёт»: создаёт пару источников (200 + шапка).
        write.MapPost("/files/{fileId:guid}/pdf-sources", async (
            Guid fileId, PdfSourceRequest req, IDataSetService svc, CancellationToken ct) =>
        {
            try
            {
                var result = await svc.CreatePdfSourceAsync(fileId, new CreatePdfSourceInput(req.Name, req.Tags, req.Profile), ct);
                return result is null ? Results.NoContent() : Results.Ok(result);
            }
            catch (InvalidRequestException ex) { return Results.BadRequest(new { error = ex.Message }); }
            catch (NotFoundException ex) { return Results.NotFound(new { error = ex.Message }); }
        });

        // Предполётная проверка распознавания (issue #801): отказ ДО постановки задачи. Задача,
        // которая стартует и выясняет негодность движка на сто восемьдесят седьмом листе, — это то
        // же самое молчание, только через два часа. Отвечает сервер: копия правила на клиенте
        // разъехалась бы с этой (тот же урок, что у бейджа «не участвует», #797).
        static async Task<IResult?> BlockedAsync(IRecognitionPreflight preflight, CancellationToken ct)
            => await preflight.CheckAsync(ct) is { } b
                ? Results.UnprocessableEntity(new { error = b.Message, code = b.Code })
                : null;

        // Распознавание PDF-набора (issue #38/#44, набор-centric) — по fileId, для ВСЕХ профилей (unifies
        // VERB вызова: ГОСТ и «Счёт» теперь оба входят через fileId, не только ГОСТ). confirm=true
        // подтверждает перезапись ручной правки разбиения (409 без него, только ГОСТ). Долгая операция
        // (ГОСТ, минуты) → фоновая задача, 202+jobId; короткая (Счёт, секунды) → синхронно, 200.
        // Запуск и его защиты (порядок «уже идёт» → предполёт → confirm) — в IOperationLauncher:
        // то же ядро зовёт MCP (issue #898).
        write.MapPost("/files/{fileId:guid}/recognize", async (Guid fileId, bool? confirm, IOperationLauncher launcher, ClaimsPrincipal user, CancellationToken ct) =>
        {
            try
            {
                var launch = await launcher.RecognizeFileAsync(fileId, UserId(user), confirm ?? false, ct);
                if (launch is null) return Results.NotFound();
                if (launch.Blocked is { } b) return Results.UnprocessableEntity(new { error = b.Message, code = b.Code });
                return launch.JobId is { } jobId
                    ? Results.Accepted($"/api/jobs/active", new { jobId })
                    : Results.Ok();
            }
            catch (InvalidRequestException ex) { return Results.BadRequest(new { error = ex.Message }); }
            catch (ConflictException ex) { return Results.Conflict(new { error = ex.Message }); }
        });

        // confirm=true — подтверждение перезаписи ручной корректировки разбиения (см.
        // ApplyGroupingAsync); без него, если источник уже правился вручную, — 409 Conflict.
        write.MapPost("/sources/{sourceId:guid}/recognize", async (Guid sourceId, bool? confirm, IOperationLauncher launcher, ClaimsPrincipal user, CancellationToken ct) =>
        {
            try
            {
                var launch = await launcher.RecognizeSourceAsync(sourceId, UserId(user), confirm ?? false, ct);
                if (launch is null) return Results.NotFound();
                if (launch.Blocked is { } b) return Results.UnprocessableEntity(new { error = b.Message, code = b.Code });
                return launch.JobId is { } jobId
                    ? Results.Accepted($"/api/jobs/active", new { jobId })
                    : Results.Ok(launch.Source);
            }
            catch (InvalidRequestException ex) { return Results.BadRequest(new { error = ex.Message }); }
            catch (ConflictException ex) { return Results.Conflict(new { error = ex.Message }); }
        });

        // ── Редактор разбиения PDF — на уровне НАБОРА (issue #38, fileId) ─────

        read.MapGet("/files/{fileId:guid}/pages", async (Guid fileId, IDataSetService svc, CancellationToken ct) =>
        {
            try
            {
                var result = await svc.GetPagesAsync(fileId, ct);
                return result is null ? Results.NotFound() : Results.Ok(result);
            }
            catch (InvalidRequestException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });

        read.MapGet("/files/{fileId:guid}/pages/{pageIndex:int}/thumbnail", async (Guid fileId, int pageIndex, int? dpi, IDataSetService svc, CancellationToken ct) =>
        {
            try
            {
                // dpi: 96 (миниатюра по умолчанию) … 200 (крупный просмотр листа глазами). Ограничиваем, чтобы
                // растр не разрастался до неподъёмного размера на больших форматах (А1/А0).
                var effectiveDpi = Math.Clamp(dpi ?? 96, 96, 200);
                var png = await svc.GetPageThumbnailAsync(fileId, pageIndex, ct, effectiveDpi);
                return png is null ? Results.NotFound() : Results.File(png, "image/png");
            }
            catch (InvalidRequestException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });

        write.MapPut("/files/{fileId:guid}/grouping", async (Guid fileId, ApplyGroupingRequest req, IDataSetService svc, CancellationToken ct) =>
        {
            try
            {
                var input = new ApplyGroupingInput(req.Groups.Select(g => new GostGroupingGroupDto(g.Kind, g.Code, g.Name, g.PageIndices, g.Tags)).ToList());
                var result = await svc.ApplyGroupingAsync(fileId, input, ct);
                return result is null ? Results.NotFound() : Results.Ok(result);
            }
            catch (InvalidRequestException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });

        // Вырезать документы заново по текущему разбиению (issue #1534): выход, который называют копия
        // и восстановление, когда частей нет в хранилище. Тела нет — режется то, что лежит на наборе.
        write.MapPost("/files/{fileId:guid}/grouping/recut", async (Guid fileId, IDataSetService svc, CancellationToken ct) =>
        {
            try
            {
                var result = await svc.RecutGroupingAsync(fileId, ct);
                return result is null ? Results.NotFound() : Results.Ok(result);
            }
            catch (InvalidRequestException ex) { return Results.BadRequest(new { error = ex.Message }); }
            catch (ConflictException ex) { return Results.Conflict(new { error = ex.Message }); }
        });

        // Лёгкая установка тэгов документа (тип таблицы) — без пересборки разбиения.
        write.MapPut("/files/{fileId:guid}/document-tags", async (
            Guid fileId, SetDocumentTagsRequest req, IDataSetService svc, CancellationToken ct) =>
        {
            try
            {
                var result = await svc.SetDocumentTagsAsync(fileId, req.FirstPageIndex, req.Tags ?? [], ct);
                return result is null ? Results.NotFound() : Results.Ok(result);
            }
            catch (InvalidRequestException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });

        // Привязка профиля распознавания к группе листов (issue #410) — тоже точечно, без пересборки
        // разбиения: иначе правка параметров стирала бы уже распознанное сырьё таблицы.
        write.MapPut("/files/{fileId:guid}/document-profile", async (
            Guid fileId, SetDocumentProfileRequest req, IDataSetService svc, CancellationToken ct) =>
        {
            try
            {
                var result = await svc.SetDocumentProfileAsync(fileId, req.FirstPageIndex, req.ProfileId, ct);
                return result is null ? Results.NotFound() : Results.Ok(result);
            }
            catch (InvalidRequestException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });

        // Профили распознавания НАБОРА (issue #412): штамп/обложка-титул/счёт — они работают на уровне
        // файла целиком, в отличие от таблиц (те привязываются к группе листов).
        write.MapPut("/files/{fileId:guid}/recognition-profiles", async (
            Guid fileId, SetFileProfilesRequest req, IDataSetService svc, CancellationToken ct) =>
        {
            try
            {
                var ok = await svc.SetFileRecognitionProfilesAsync(fileId, req.Profiles ?? new Dictionary<string, Guid?>(), ct);
                return ok ? Results.NoContent() : Results.NotFound();
            }
            catch (InvalidRequestException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });

        // Распознать таблицу помеченного документа (спецификация/кабельный журнал) → отдельный табличный
        // источник. Vision-вызов (минуты на большом документе) → фоновая задача, 202+jobId сразу.
        write.MapPost("/files/{fileId:guid}/recognize-table", async (
            Guid fileId, RecognizeTableRequest req, IJobService jobs, IRecognitionPreflight preflight, ClaimsPrincipal user, CancellationToken ct) =>
        {
            if (await jobs.HasActiveForTargetAsync(UserId(user), fileId, ct))
                return Results.Conflict(new { error = "По этому набору уже идёт распознавание." });
            if (await BlockedAsync(preflight, ct) is { } blocked) return blocked;
            var payload = JsonSerializer.Serialize(new { firstPageIndex = req.FirstPageIndex });
            var jobId = await jobs.EnqueueAsync(JobKind.RecognizeTable, UserId(user), fileId, "Распознавание таблицы", payload, ct);
            return Results.Accepted($"/api/jobs/active", new { jobId });
        });

        // Точечное перераспознавание ОДНОГО документа набора (не всего альбома, P6) → фоновая задача.
        write.MapPost("/files/{fileId:guid}/recognize-document", async (
            Guid fileId, RecognizeTableRequest req, IJobService jobs, IRecognitionPreflight preflight, ClaimsPrincipal user, CancellationToken ct) =>
        {
            if (await jobs.HasActiveForTargetAsync(UserId(user), fileId, ct))
                return Results.Conflict(new { error = "По этому набору уже идёт распознавание." });
            if (await BlockedAsync(preflight, ct) is { } blocked) return blocked;
            var payload = JsonSerializer.Serialize(new { firstPageIndex = req.FirstPageIndex });
            var jobId = await jobs.EnqueueAsync(JobKind.RecognizeDocument, UserId(user), fileId, "Перераспознавание документа", payload, ct);
            return Results.Accepted($"/api/jobs/active", new { jobId });
        });

        // Обработка (Filter/Transformation/Sort) — лёгкая правка, не трогает файл/кэш схемы.
        // Правится ПО ЧАСТЯМ (issue #1139): поле, которого в теле нет, не трогается; присланное
        // значением null — сбрасывается. Тело берём как есть, а не привязкой к записи: та не
        // отличила бы одно от другого (разбор — SourceProcessingBody). Тело называет версию обработки,
        // с которой открыт диалог (issue #1141): источник тем временем изменили — 409 общим обработчиком.
        write.MapPut("/sources/{sourceId:guid}/processing", async (
            Guid sourceId, JsonElement body, ClaimsPrincipal user, IRequestDataAccessResolver access,
            IDataSetService svc, CancellationToken ct) =>
        {
            if (!SourceProcessingBody.TryParse(body, out var input, out var refusal))
                return Results.BadRequest(new { error = refusal });
            try
            {
                var result = await svc.SetSourceProcessingAsync(sourceId, input, await access.ForAsync(user, ct), ct);
                return result is null ? Results.NotFound() : Results.Ok(result);
            }
            catch (InvalidRequestException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });

        // Применить шаблон (Extraction, если задана в шаблоне, + Filter/Transformation/Sort) —
        // copy-on-apply, единожды; Extraction триггерит пере-парсинг файла.
        write.MapPost("/sources/{sourceId:guid}/apply-template/{templateId:guid}", async (
            Guid sourceId, Guid templateId, ClaimsPrincipal user, IRequestDataAccessResolver access,
            IDataSetService svc, CancellationToken ct) =>
        {
            try
            {
                var result = await svc.ApplyProcessingTemplateAsync(sourceId, templateId, await access.ForAsync(user, ct), ct);
                return result is null ? Results.NotFound() : Results.Ok(result);
            }
            catch (InvalidRequestException ex) { return Results.BadRequest(new { error = ex.Message }); }
            catch (NotFoundException ex) { return Results.NotFound(new { error = ex.Message }); }
        });

        // ── Шаблоны обработки (переиспользуемые рецепты Extraction + Filter/Transformation/Sort) ─────────

        read.MapGet("/processing-templates", async (IDataSetService svc, CancellationToken ct) =>
            Results.Ok(await svc.ListProcessingTemplatesAsync(ct)));

        write.MapPost("/processing-templates", async (ProcessingTemplateRequest req, IDataSetService svc, CancellationToken ct) =>
        {
            var input = new CreateProcessingTemplateInput(
                req.Name, req.SheetOrPath, req.ColumnExpressions, req.RowFilter, req.ComputedColumns, req.SortSpec);
            return Results.Ok(await svc.CreateProcessingTemplateAsync(input, ct));
        });

        write.MapPut("/processing-templates/{id:guid}", async (
            Guid id, ProcessingTemplateRequest req, IDataSetService svc, CancellationToken ct) =>
        {
            var input = new UpdateProcessingTemplateInput(
                req.Name, req.SheetOrPath, req.ColumnExpressions, req.RowFilter, req.ComputedColumns, req.SortSpec);
            var result = await svc.UpdateProcessingTemplateAsync(id, input, ct);
            return result is null ? Results.NotFound() : Results.Ok(result);
        });

        // «Сохранить как шаблон» (issue #1141): содержимое берёт сервер из сохранённого источника, а не
        // страница из своей копии; версия обработки обязательна, как у правки (409, если не совпала).
        write.MapPost("/sources/{sourceId:guid}/processing-template", async (
            Guid sourceId, TemplateFromSourceRequest req, IDataSetService svc, CancellationToken ct) =>
        {
            if (SourceIfMatch.Refuse(req.IfMatch, "Шаблон не сохранён") is { } refused) return refused;
            var result = await svc.CreateProcessingTemplateFromSourceAsync(sourceId, req.Name ?? "", req.IfMatch, ct);
            return result is null ? Results.NotFound() : Results.Ok(result);
        });

        write.MapDelete("/processing-templates/{id:guid}", async (Guid id, IDataSetService svc, CancellationToken ct) =>
            await svc.DeleteProcessingTemplateAsync(id, ct) ? Results.NoContent() : Results.NotFound());
    }

    private static async Task<byte[]> ReadBytesAsync(IFormFile file, CancellationToken ct)
    {
        await using var stream = file.OpenReadStream();
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms, ct);
        return ms.ToArray();
    }

    private record AutoMapRequest(AutoMapFieldDto[] Fields);
    private record AutoMapFieldDto(string Key, string Title);
    private record SourceRequest(string Name, string SheetOrPath, ColumnExprDto[]? ColumnExpressions, string? IfMatch);
    private record RenameSourceRequest(string Name);
    private record DuplicateSourceRequest(string? Name);
    /// <param name="ByIdColumn">Колонка с Ид существующего документа (issue #725): непустая = строка
    /// целиком становится ссылкой на документ, маппинг в этом режиме не задаётся.</param>
    private record MaterializationRequest(Guid? TypeId, Dictionary<string, string>? Mapping,
        MaterializeDiscriminatorConfig? Discriminator, string? ByIdColumn, string? IfMatch);
    private record MaterializePreviewRequest(Guid? TypeId, Dictionary<string, string>? Mapping, int? MaxRows,
        MaterializeDiscriminatorConfig? Discriminator, string? ByIdColumn);
    private record ProcessingTemplateRequest(
        string Name, string? SheetOrPath, ColumnExprDto[]? ColumnExpressions,
        object? RowFilter, object? ComputedColumns, object? SortSpec);
    private record TemplateFromSourceRequest(string? Name, string? IfMatch);
    private record ExpressionPreviewRequest(string RowSelector, string? Expr);
    private record PdfSourceRequest(string Name, string[]? Tags, string? Profile);
    private record ApplyGroupingRequest(ApplyGroupingGroupRequest[] Groups);
    private record ApplyGroupingGroupRequest(GostGroupKind Kind, string? Code, string? Name, int[] PageIndices, string[]? Tags);
    private record SetDocumentTagsRequest(int FirstPageIndex, string[]? Tags);
    private record RecognizeTableRequest(int FirstPageIndex);
    private record SetDocumentProfileRequest(int FirstPageIndex, Guid? ProfileId);
    private record SetFileProfilesRequest(Dictionary<string, Guid?>? Profiles);

    private static Guid UserId(ClaimsPrincipal user)
        => Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.FindFirstValue("sub")!);
}
