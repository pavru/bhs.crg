using BHS.CRG.Api.Endpoints.Account;
using BHS.CRG.Api.Endpoints.Attachments;
using BHS.CRG.Api.Endpoints.Auth;
using BHS.CRG.Api.Endpoints.Files;
using BHS.CRG.Api.Endpoints.Field;
using BHS.CRG.Api.Endpoints.Backup;
using BHS.CRG.Api.Endpoints.Maintenance;
using BHS.CRG.Api.Endpoints.Support;
using BHS.CRG.Api.Endpoints.Catalog;
using BHS.CRG.Api.Endpoints.Core;
using BHS.CRG.Api.Endpoints.Recognition;
using BHS.CRG.Api.Endpoints.DataSets;
using BHS.CRG.Api.Endpoints.Documents;
using BHS.CRG.Modules;
using BHS.CRG.Api.Endpoints.Email;
using BHS.CRG.Api.Endpoints.Subscriptions;
using BHS.CRG.Api.Endpoints.Generation;
using BHS.CRG.Api.Endpoints.Reconciliation;
using BHS.CRG.Api.Endpoints.Resolution;
using BHS.CRG.Api.Endpoints.Templates;
using BHS.CRG.Api.Endpoints.Settings;
using BHS.CRG.Api.Endpoints.Users;
using BHS.CRG.Api.Endpoints.Activity;
using BHS.CRG.Api.Endpoints.Schema;
using BHS.CRG.Api.Endpoints.Notifications;
using BHS.CRG.Api.Endpoints.Jobs;
using BHS.CRG.Api.Endpoints.Onec;

namespace BHS.CRG.Api.Configuration;

/// <summary>
/// Карта эндпоинтов (вынесено из <c>Program.cs</c>, issue #1030). Порядок перенесён дословно:
/// модули (<c>MapAppModules</c>) регистрируются там же, где и стояли.
/// </summary>
internal static class EndpointMap
{
    /// <summary>Все маршруты приложения одним вызовом.</summary>
    internal static void MapAppEndpoints(this WebApplication app)
    {
    app.MapAttachmentEndpoints();
    app.MapFileKindEndpoints();
    app.MapAuthEndpoints();
    app.MapAccountEndpoints();
    app.MapRecentRecordEndpoints();
    app.MapUserEndpoints();
    app.MapRoleEndpoints();
    app.MapActivityEndpoints();
    app.MapBackupEndpoints();
    app.MapBugReportEndpoints();
    app.MapMaintenanceEndpoints();
    app.MapCatalogEndpoints();
    app.MapPrimitiveTypeEndpoints();
    app.MapEnumTypeEndpoints();
    app.MapRecognitionProfileEndpoints();

    // MCP-эндпоинт (issue #415) — под той же аутентификацией, что и REST: агент действует ОТ ИМЕНИ
    // пользователя своим JWT, поэтому отдельной модели доступа не заводим.
    //
    // Метка канала (issue #1336): всё, что сделано через этот адрес, журнал подписывает каналом `mcp` —
    // автор журнала читает её из метаданных адреса, а не из пути (HttpContextActivityActor).
    app.MapMcp("/mcp").RequireAuthorization()
        .WithMetadata(BHS.CRG.Domain.Activity.ActivityChannel.Mcp);
    app.MapDocumentTypeEndpoints();
    app.MapCommonDataEndpoints();
    app.MapNomenclatureIntakeEndpoints();
    app.MapTemplateEndpoints();
    app.MapTemplateAssetEndpoints();
    app.MapTypstUserLibEndpoints();
    // Стройки и разделы — справочник ядра (CORE-5, issue #960). Комплекты документов
    // регистрирует модуль исполнительной документации: см. IdModule.MapEndpoints.
    app.MapConstructionEndpoints();
    app.MapConstructionProgressEndpoints();
    app.MapPeriodEndpoints();
    // Сотрудники — справочник ядра (CORE-7, issue #962). Дверь тонкая: хранение общее с каталогом,
    // своя она ради отдельного права core.employees.*.
    app.MapEmployeeEndpoints();
    // Виды работ — классификатор ядра (CORE-8, WORK-59): своя дверь ради права core.worktypes.edit,
    // общий адрес справочников их не пишет.
    app.MapWorkTypeEndpoints();
    app.MapWorkVariantEndpoints();
    // Подсказки поля по ранее введённому (issue #1530): права — в службе, по виду типов семьи поля.
    app.MapFieldSuggestionEndpoints();
    // Поиск записей для палитры (shell-05, CORE-34): права — у каждой группы, ключом её списка.
    app.MapRecordSearchEndpoints();
    // Таблицы модулей (ТЗ CORE-33, G1b, issue #1089): ключ проверяет служба по объявлению таблицы.
    app.MapTableEndpoints();
    // Очереди Главной (shell-08, ТЗ UI-34): ключи у каждой очереди свои — по объявлению модуля.
    app.MapHomeEndpoints();
    app.MapGenerationEndpoints();
    app.MapRecordPrintEndpoints();

    // Адреса включённых модулей — каждый в своей группе (см. AppModuleExtensions.MapAppModules).
    app.MapAppModules();
    app.MapFieldEndpoints();
    app.MapDataSetEndpoints();
    app.MapDataSetBindingEndpoints();
    app.MapDataSetBindingTemplateEndpoints();
    app.MapReconciliationEndpoints();
    app.MapObservationEndpoints();
    app.MapObjectResolveEndpoints();
    app.MapSettingsEndpoints();
    app.MapInstanceIdentityEndpoints();
    app.MapModuleSettingsEndpoints();
    app.MapFieldMappingEndpoints();
    app.MapAccountingCurrencyEndpoints();
    // Название и логотип (ТЗ CORE-25.1, issue #967). Чтение анонимно — оформление стоит на входе.
    app.MapBrandingEndpoints();
    app.MapPrintProfileEndpoints();
    app.MapUpdateEndpoints();
    app.MapEmailEndpoints();
    app.MapSubscriptionEndpoints();

    // Версия приложения (для отображения в UI и трассировки сборок). Анонимно — виден и на странице входа.
    // Сам номер версии анонимен намеренно, а git-хеш и дата сборки — нет: репозиторий публичный, и по
    // хешу сборка сопоставляется с историей до конкретного коммита. Вошедшему пользователю они видны.
    app.MapGet("/api/version", (HttpContext ctx) =>
    {
        var asm = System.Reflection.Assembly.GetEntryAssembly()!;
        var info = asm.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .Cast<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion ?? "0.0.0";
        var parts = info.Split('+', 2); // "0.1.0+<sha>"
        if (ctx.User.Identity?.IsAuthenticated != true)
            return Results.Ok(new { version = parts[0], commit = "", buildDate = (DateTimeOffset?)null });

        var commit = parts.Length > 1 ? parts[1][..Math.Min(7, parts[1].Length)] : ""; // короткий sha для показа
        DateTimeOffset? buildDate = null;
        try { buildDate = File.GetLastWriteTimeUtc(asm.Location); } catch { /* single-file/unknown */ }
        return Results.Ok(new { version = parts[0], commit, buildDate });
    }).AllowAnonymous();
    app.MapNotificationsEndpoints();
    app.MapJobsEndpoints();
    app.MapOnecNomenclatureEndpoints();
    app.MapTagsEndpoints();
    }
}
