using System.Security.Claims;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Api.Endpoints.Documents;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.Documents;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Objects;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Modules;
using Mediator;

namespace BHS.CRG.Api.Endpoints.Core;

/// <summary>
/// Классификатор видов работ — дверь ядра (ТЗ CORE-8, решение владельца WORK-59 от 22.10.2026).
///
/// <para><b>Своя дверь ради ПРАВА.</b> Классификатор ведёт сметчик: сопоставляя строки сметы с видами
/// работ, он заводит недостающий вид прямо из окна сопоставления (PLAN-6.1). Общих данных он не правит
/// — <c>core.catalog.edit</c> у него нет, — и на общем адресе право <c>core.worktypes.edit</c> было бы
/// галкой, которая ничего не открывает (до этой двери оно ею и было). Поэтому записи типа «ВидРаботы»
/// пишутся только здесь, а общий адрес их отвергает с адресом этой двери
/// (<see cref="OwnDoorTypes.RefuseCommonPathAsync" />).</para>
///
/// <para>Дверь тонкая, как у сотрудников (<see cref="EmployeeEndpoints" />): вид работы — запись общих
/// данных, и зовутся те же команды. Чтение — под <c>core.catalog.read</c>: классификатор читают все,
/// кто видит справочники.</para>
///
/// <para><b>Версия — на КАЖДОМ пишущем адресе</b>, кроме заведения (у новой записи версии ещё нет), —
/// включая удаление и архив. Общий адрес архивирует без версии; новая дверь этого послабления не
/// наследует (ТЗ AUTH-9). Удаление и архив сверяют версию ДО команды: у этих команд параметра версии
/// нет, и окно между сверкой и записью остаётся — правка содержимого в него не попадает (архив и
/// удаление содержимого не пишут), а правка, успевшая раньше, сверку не проходит.</para>
/// </summary>
public static class WorkTypeEndpoints
{
    /// <summary>Адрес двери — его же называет отказ общего адреса.</summary>
    public const string Door = "/api/work-types";

    public static void MapWorkTypeEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup(Door)
            .RequireAuthorization(AppPolicies.Permission(CorePermissions.CatalogRead));
        var edit = app.MapGroup(Door)
            .RequireAuthorization(AppPolicies.Permission(CorePermissions.WorkTypesEdit));
        WorkTypeGroupEndpoints.Map(g, edit);

        // Список — с обязательным назначением, как у общего адреса (issue #1185): классификатор кормит
        // и выбор вида работы (архивных нет), и страницу справочника (архивные на месте).
        g.MapGet("/", async (string? purpose, string? q, Guid? groupId, bool? ungrouped, CatalogScope? scope, Guid? scopeId,
            bool? forSavedReferences, IMediator m, IRepository<DocumentType> types, AppDbContext db, CancellationToken ct) =>
        {
            if (CommonDataEndpoints.Purpose(purpose) is not { } records) return CommonDataEndpoints.PurposeRequired();
            var all = await types.GetAllAsync(ct);
            // Справочник проверяется ПОСЛЕ права и назначения: неправильный запрос — 400 и без справочника,
            // а состояние справочника не открывается тому, кому он не виден (ворота группы — 403 раньше).
            var selection = OwnDoorTypes.Select(all);
            var family = records == RecordsFor.Display && (scope is not null || forSavedReferences == true)
                ? OwnDoorTypes.ReferenceFamily(selection, CoreRecordTypes.WorkTypeCode)
                : selection.ByCode.GetValueOrDefault(CoreRecordTypes.WorkTypeCode)?.Types;
            if (family is null) return DirectoryMissingResult(all);

            // Поиск и короткая форма используют ключи фактического типа записи.
            var units = UnitTypes(all);
            var keys = family.ToDictionary(pair => pair.Key, pair => WorkTypeKeys.Of(pair.Value, all, units));
            var entries = new List<DomainObject>();
            foreach (var typeId in family.Keys)
            {
                var found = await m.Send(new ListCommonDataEntriesQuery(records, scope, scopeId, typeId), ct);
                if (string.IsNullOrWhiteSpace(q)) { entries.AddRange(found); continue; }
                entries.AddRange(found.Where(e => Matches(e, q.Trim(), keys[typeId])));
            }
            if (groupId is not null || ungrouped == true)
            {
                if (groupId is not null && ungrouped == true)
                    return Results.BadRequest(new { error = "Выберите либо ветку классификатора, либо виды без группы." });
                var matching = await WorkTypeGroupEndpoints.FilterAsync(db, groupId, ct);
                if (matching is null) return WorkTypeGroupEndpoints.GroupNotFound();
                entries.RemoveAll(entry => matching.Contains(entry.Id) == (ungrouped == true));
            }
            return Results.Ok(entries.Select(entry => WithFields(entry, keys[entry.CompositeTypeId])).Select(RecordRequests.Elide));
        });

        // По идентификатору — запись ЦЕЛИКОМ: этот путь кормит редактор (issue #520).
        g.MapGet("/{id:guid}", async (Guid id, IMediator m, IRepository<DocumentType> types, CancellationToken ct) =>
            await WorkTypeAsync(id, m, types, ct) is { } entry ? Results.Ok(CommonDataEntryDto.From(entry)) : Results.NotFound());

        edit.MapPost("/", async (CreateWorkTypeRequest req, IMediator m, IRepository<DocumentType> types, CancellationToken ct) =>
        {
            var all = await types.GetAllAsync(ct);
            var selection = OwnDoorTypes.Select(all);
            // Тип — сам классификатор либо его подтип; иной тип дверь не заводит, иначе право на
            // классификатор открывало бы заведение записей любого справочника.
            var chosenType = req.CompositeTypeId ?? selection.ByCode.GetValueOrDefault(CoreRecordTypes.WorkTypeCode)?.RootId;
            if (req.WorkType?.WorkTypeId is { } expectedType && expectedType != chosenType) return QuickTargetChanged();
            if (chosenType is not { } typeId) return DirectoryMissingResult(all);
            if (!OwnDoorTypes.Contains(selection, CoreRecordTypes.WorkTypeCode, typeId))
                return Results.BadRequest(new { error = NotAWorkType });
            var type = selection.ByType[typeId].Types[typeId];
            var unitTypes = UnitTypes(all);
            var keys = WorkTypeKeys.Of(type, all, unitTypes);
            var data = req.WorkType is null ? RecordRequests.ParseData(req.Data) : null;
            var displayName = req.DisplayName;
            if (req.WorkType is { } quick)
            {
                if (req.Data is not null || string.IsNullOrWhiteSpace(quick.Code)
                    || string.IsNullOrWhiteSpace(quick.Name) || quick.UnitId == Guid.Empty)
                    return Results.BadRequest(new { error = "Назовите код, наименование и единицу нового вида работы отдельными полями." });
                if (quick.UnitTypeId is { } expectedTarget && expectedTarget != keys.UnitTypeId)
                    return QuickTargetChanged();
                if (keys is not { WriteCode: { } code, WriteName: { } name, Unit: { } unit, UnitTypeId: { } target }
                    || code == name || code == unit || name == unit)
                    return Results.Conflict(new { error = "В схеме вида работы нужно сопоставить код, наименование и единицу." });
                var targetFamily = CoreDirectories.Descendants(all, [target]);
                var unitRows = await m.Send(new ListCommonDataEntriesQuery(RecordsFor.Choice, CatalogScope.System,
                    Ids: [quick.UnitId]), ct);
                if (!unitRows.Any(row => row.ScopeId is null && targetFamily.ContainsKey(row.CompositeTypeId)
                    && unitTypes.Contains(row.CompositeTypeId)))
                    return Results.BadRequest(new { error = "Выберите действующую единицу измерения из справочника этого поля." });
                data = JsonSerializer.SerializeToDocument(new Dictionary<string, object>
                {
                    [code] = quick.Code.Trim(),
                    [name] = quick.Name.Trim(),
                    [unit] = new Dictionary<string, object>
                    {
                        ["$ref"] = "catalog", ["entryId"] = quick.UnitId, ["displayName"] = quick.UnitName ?? "",
                    },
                });
                displayName = $"{quick.Code.Trim()} {quick.Name.Trim()}";
            }
            if (data is null) return Results.BadRequest(new { error = RecordRequests.DataNotJson });

            try
            {
                return Results.Ok(WithFields(await m.Send(new CreateCommonDataEntryCommand(
                    displayName, typeId, data, Scope(req.Scope), req.ScopeId, req.Aliases,
                    req.CreateAnyway ?? false, req.RefsStandIn), ct), keys));
            }
            // Тот же ответ, что у общего адреса (issue #1185): вид с тем же кодом лежит в архиве, и экран
            // предлагает вернуть его кнопкой или завести, подтвердив.
            catch (ArchivedTwinException ex) { return RecordRequests.ArchivedTwin(ex); }
        });

        edit.MapPut("/{id:guid}", async (
            Guid id, UpdateWorkTypeRequest req, HttpRequest http, IMediator m, IRepository<DocumentType> types,
            ClaimsPrincipal user, DataAccessResolver access, CancellationToken ct) =>
        {
            if (await WorkTypeAsync(id, m, types, ct) is not { } entry) return Results.NotFound();
            if (Seen(http, entry, out var seen) is { } refused) return refused;
            // Отсутствующее «data» — отказ, а не пустой объект: правка заменяет запись целиком, и
            // подстановка «{}» стёрла бы код, единицу и признаки, ответив 200 (как у сотрудников).
            if (req.Data is null) return Results.BadRequest(new { error = DataRequired });
            if (RecordRequests.ParseData(req.Data) is not { } data) return Results.BadRequest(new { error = RecordRequests.DataNotJson });

            return Results.Ok(CommonDataEntryDto.From(await m.Send(new UpdateCommonDataEntryCommand(
                // Псевдонимы, о которых запрос молчит, остаются: null команда читает как «очистить».
                id, req.DisplayName, data, await access.ForAsync(user, ct), seen,
                req.Aliases ?? [.. entry.Aliases]), ct)));
        });

        edit.MapDelete("/{id:guid}", async (
            Guid id, HttpRequest http, IMediator m, IRepository<DocumentType> types, ClaimsPrincipal user,
            IUserPermissions permissions, CancellationToken ct) =>
        {
            if (await WorkTypeAsync(id, m, types, ct) is not { } entry) return Results.NotFound();
            if (Seen(http, entry, out _) is { } refused) return refused;

            try { await m.Send(new DeleteCommonDataEntryCommand(id), ct); return Results.NoContent(); }
            catch (NotFoundException) { return Results.NotFound(); }
            // Тело отказа — то же, что у общего адреса: выходы «в архив» и «удалить, потеряв ссылки»
            // у вида работы те же (issue #1185, #1187).
            catch (ConflictException ex) { return await RecordRefusal.ConflictAsync(ex, id, m, user, permissions, ct); }
        });

        edit.MapPost("/{id:guid}/archive", (Guid id, HttpRequest http, IMediator m, IRepository<DocumentType> types,
            IServiceScopeFactory scopes, CancellationToken ct) => SetArchiveAsync(id, true, http, m, types, scopes, ct));
        edit.MapPost("/{id:guid}/unarchive", (Guid id, HttpRequest http, IMediator m, IRepository<DocumentType> types,
            IServiceScopeFactory scopes, CancellationToken ct) => SetArchiveAsync(id, false, http, m, types, scopes, ct));
    }

    /// <summary>Архив и возврат — общим помощником дверей (<see cref="OwnDoorWrites.SetArchiveAsync" />): ответ несёт новую версию.</summary>
    private static async Task<IResult> SetArchiveAsync(
        Guid id, bool archived, HttpRequest http, IMediator m, IRepository<DocumentType> types,
        IServiceScopeFactory scopes, CancellationToken ct)
    {
        if (await WorkTypeAsync(id, m, types, ct) is not { } entry) return Results.NotFound();
        if (Seen(http, entry, out _) is { } refused) return refused;
        return await OwnDoorWrites.SetArchiveAsync(id, archived, m, scopes, ct);
    }

    /// <summary>
    /// Запись — если это вид работы; иначе <c>null</c> и 404 у звавшего. Проверка обязательна на КАЖДОМ
    /// адресе с идентификатором: без неё право на классификатор открывало бы правку любой записи общих
    /// данных. 404, а не 403: существование чужой записи за этой дверью не подтверждается.
    /// </summary>
    internal static async Task<DomainObject?> WorkTypeAsync(Guid id, IMediator m, IRepository<DocumentType> types, CancellationToken ct)
    {
        var entry = await m.Send(new GetCommonDataEntryQuery(id), ct);
        if (entry is null || entry.IsDocument) return null;
        var selection = OwnDoorTypes.Select(await types.GetAllAsync(ct));
        return OwnDoorTypes.Contains(selection, CoreRecordTypes.WorkTypeCode, entry.CompositeTypeId) ? entry : null;
    }

    /// <summary>Версия из <c>If-Match</c> — общим помощником дверей, отказ — словами вида работы.</summary>
    private static IResult? Seen(HttpRequest http, DomainObject entry, out string seen) =>
        OwnDoorWrites.Seen(http, entry, Moved, out seen);

    internal static HashSet<Guid> UnitTypes(IReadOnlyList<DocumentType> all) =>
        CoreDirectories.ReferenceFamily(all, CoreRecordTypes.UnitCode)?.Keys.ToHashSet() ?? [];

    internal static CommonDataEntryDto WithFields(DomainObject entry, WorkTypeKeys keys)
    {
        var data = entry.Data.RootElement;
        var codeKey = keys.ReadCodeKey(data);
        return CommonDataEntryDto.From(entry) with
        {
            WorkTypeFields = new(codeKey, keys.Name, keys.ReadUnitKey(data), CoreDirectories.Text(data, codeKey)),
        };
    }

    /// <summary>Совпадает ли вид работы с поиском: код, наименование, название записи, псевдонимы.</summary>
    private static bool Matches(DomainObject entry, string q, WorkTypeKeys keys)
    {
        var data = entry.Data.RootElement;
        return new[] { CoreDirectories.Text(data, keys.ReadCodeKey(data)), CoreDirectories.Text(data, keys.Name), entry.DisplayName }
            .Concat(entry.Aliases)
            .Any(text => text?.Contains(q, StringComparison.CurrentCultureIgnoreCase) == true);
    }

    /// <summary>
    /// Уровень записи. Умолчание — «Система»: классификатор — компании, а не стройки (CORE-8). Уровень
    /// принимается, как у общего адреса: форма каталога стройки, заводящая вид, положила бы его иначе
    /// не туда, где его ищут.
    /// </summary>
    private static CatalogScope Scope(string? scope) => scope switch
    {
        "Set" => CatalogScope.Set,
        "Section" => CatalogScope.Section,
        "Construction" => CatalogScope.Construction,
        _ => CatalogScope.System,
    };

    private const string Moved =
        "Вид работы тем временем изменили, и действие не выполнено. Откройте его заново и повторите.";

    /// <summary>Нет справочника единиц, на который ссылается вид работы: классификатору не на что ссылаться.</summary>
    public const string UnitMissing = "unit-missing";

    /// <summary>Справочник единиц есть, а классификатор ещё не заведён — он появится при следующем запуске.</summary>
    public const string NotCreated = "not-created";

    /// <summary>
    /// Отказ «классификатор не заведён» с причиной ([WORK-59] [CORE-20.4]): пустой классификатор — 200 и
    /// пустой список, а незаведённый — этот отказ, иначе «видов работ нет» и «завести их некуда» выглядели
    /// бы одинаково. Тело — как у двери сотрудников (<see cref="EmployeeEndpoints.DirectoryMissingResult" />),
    /// код — ТА ЖЕ константа: две константы одного кода однажды разошлись бы, и клиент перестал бы узнавать
    /// один из отказов. Причины и выходы свои: у сотрудников кнопка «Завести», здесь — перезапуск.
    ///
    /// <para>Единицы ищутся тем же правилом, что и сам классификатор (<see cref="CoreDirectories.Family" />,
    /// по коду): наполнение при запуске ищет цель ссылки так же, и причина не обещает того, чего запуск не
    /// сделает.</para>
    /// </summary>
    internal static IResult DirectoryMissingResult(IReadOnlyList<DocumentType> all)
    {
        foreach (var code in new[] { CoreRecordTypes.WorkTypeCode, CoreRecordTypes.UnitCode })
            if (CoreDirectories.Root(all, code).Ambiguous) return AmbiguousDirectory(code);
        var units = CoreDirectories.Family(all, CoreRecordTypes.UnitCode) is not null;
        return Results.Conflict(new
        {
            code = EmployeeAccountReads.DirectoryMissing,
            reason = units ? NotCreated : UnitMissing,
            error = units ? NotCreatedText : UnitMissingText,
        });
    }

    internal static IResult AmbiguousDirectory(string typeCode) => Results.Conflict(new
    {
        code = "directory-missing",
        reason = "ambiguous-root",
        error = $"Нельзя выбрать корень «{typeCode}»: найдено несколько вариантов написания кода.",
    });

    private static IResult QuickTargetChanged() => Results.Conflict(new
    {
        code = "unit-target-changed",
        error = "Цель поля единицы измерения изменилась. Выберите единицу заново.",
    });

    private const string UnitMissingText =
        "Классификатор видов работ ещё не заведён: нет справочника единиц измерения, на который ссылается " +
        "вид работы. Заведите справочник единиц — классификатор появится при следующем запуске.";

    private const string NotCreatedText =
        "Классификатор видов работ ещё не заведён. Справочник единиц уже есть — классификатор появится при " +
        "следующем запуске приложения.";

    private const string DataRequired =
        "В запросе нет поля «data» с реквизитами. Правка заменяет вид работы целиком, поэтому пустое " +
        "значение стёрло бы его код, единицу и признаки. Пришлите реквизиты, которые должны остаться.";

    private const string NotAWorkType =
        "Названный тип — не вид работы: этим адресом заводятся только записи классификатора видов работ и его " +
        "подтипов. Записи других справочников заводятся общим адресом /api/common-data.";

    /// <summary>
    /// Тип необязателен: без него — сам классификатор. Названный обязан быть им или его подтипом —
    /// иначе форма каталога, заводящая запись подтипа, молча получила бы запись корневого типа.
    /// </summary>
    private record CreateWorkTypeRequest(
        string DisplayName, string? Data, string[]? Aliases, bool? CreateAnyway = null, string? Scope = null, Guid? ScopeId = null,
        Guid? RefsStandIn = null, Guid? CompositeTypeId = null, QuickWorkType? WorkType = null);

    private sealed record QuickWorkType(string? Code, string? Name, Guid UnitId, string? UnitName,
        Guid? WorkTypeId, Guid? UnitTypeId);

    private record UpdateWorkTypeRequest(string DisplayName, string? Data, string[]? Aliases);
}
