using System.Text;
using BHS.CRG.Api.Auth;
using BHS.CRG.Api.Modules;
using BHS.CRG.Modules;
using BHS.CRG.Application.Settings;
using BHS.CRG.Application.Activity;
using BHS.CRG.Domain.Jobs;
using BHS.CRG.Infrastructure.Settings;
using BHS.CRG.Infrastructure.Http;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Infrastructure.Onec;
using BHS.CRG.Infrastructure.Plugins;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Api.Configuration;

/// <summary>
/// Работа при старте: миграция базы, разрешение реестра тэгов, первичные данные и журнал состава
/// модулей (вынесено из <c>Program.cs</c>, issue #1030).
///
/// <para>⚠️ Реестр тэгов разрешается ЗДЕСЬ намеренно, а не лениво при первом обращении. Сторожит
/// <c>TagCatalogTests</c>: он ищет <c>GetRequiredService&lt;…TagCatalog&gt;()</c> в исходниках
/// проекта и требует РОВНО ОДНОГО вхождения — переписан в этом же разрезе, потому что прежний читал
/// <c>Program.cs</c> по имени файла.</para>
/// </summary>
internal static class StartupTasks
{
    /// <summary>Выполняется до постановки конвейера: приложение обязано упасть здесь, а не на первом запросе.</summary>
    internal static async Task RunStartupTasksAsync(this WebApplication app)
    {
    // ExcelDataReader требует регистрации кодировок для .xls файлов
    System.Text.Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    using var bootstrap = app.Services.CreateScope();
    var stopping = app.Lifetime.ApplicationStopping;
    await using var startupLock = await DatabaseStartupLock.AcquireAsync(
        bootstrap.ServiceProvider.GetRequiredService<AppDbContext>(), stopping);
    using var fencedWrites = StartupDatabaseWrites.Enter(startupLock);

    using (var scope = app.Services.CreateScope())
    {
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        // Перепись справочника ядра до и после миграции (ТЗ CORE-29/CORE-31, issue #960).
        // Расхождение — отказ старта: см. MigrationCensus, там записано почему.
        //
        // Считается ТОЛЬКО когда есть что применять: без ожидающих миграций терять данные нечему,
        // а шесть агрегатов по справочнику выполнялись бы каждым запуском — в том числе при
        // перезапуске контейнера, когда база не менялась вовсе (ревью PR #1046).
        var pending = await db.Database.GetPendingMigrationsAsync();
        var migrating = pending.Any();
        var censusBefore = migrating
            ? await BHS.CRG.Infrastructure.Persistence.MigrationCensus.ReadAsync(db)
            : null;

        // Сообщения миграций (RAISE NOTICE) — в журнал старта: так разовая починка данных называет,
        // сколько строк тронула (TemplateVersionIntegrity). Миграции идут через соединение контекста.
        if (migrating && db.Database.GetDbConnection() is Npgsql.NpgsqlConnection npgsql)
            npgsql.Notice += (_, e) => app.Logger.LogInformation("Миграция: {Notice}", e.Notice.MessageText);
        await db.Database.MigrateAsync();
        await PlanOfferAuditMaintenance.AtStartupAsync(db, app.Logger, stopping);
        await scope.ServiceProvider.GetRequiredService<InstanceIdentityStore>().InitializeAsync();
        await WorkContentMaintenance.AtStartupAsync(db, app.Logger);

        if (migrating)
        {
            var censusAfter = await BHS.CRG.Infrastructure.Persistence.MigrationCensus.ReadAsync(db);
            BHS.CRG.Infrastructure.Persistence.MigrationCensus.EnsureUnchanged(censusBefore, censusAfter);
            // В журнал — ЧТО именно сошлось. Иначе «сверка прошла» и «сверять было нечем» выглядят
            // одинаково: молчанием, — а на старой базе часть счётчиков может не посчитаться вовсе.
            app.Logger.LogInformation(
                censusBefore is null
                    ? "Миграций применено: {Count}; справочника до миграции не было — сверять было нечего"
                    : "Миграций применено: {Count}; состав справочника сошёлся: {Census}",
                pending.Count(), censusBefore?.Describe() ?? "");
        }

        // Схемы включённых модулей (ТЗ CORE-4, задача A2a этапа 2, issue #1072) — сразу за схемой ядра
        // и до любого сида: модуль вправе рассчитывать, что ядро на месте (CORE-2), а сиды и роли
        // вправе рассчитывать, что схема применена целиком. Общей транзакции у двух контекстов нет и
        // быть не может (см. ModuleDbContext), поэтому порядок здесь — единственное, что связывает две
        // миграции.
        //
        // Исключение не ловится намеренно: половинчатый старт запрещён (CORE-31). Модуль, чья схема не
        // применилась, отвечал бы отказами на каждый запрос — то есть выглядел бы сломанным модулем, а
        // не незаконченным обновлением.
        await scope.ServiceProvider.MigrateModuleSchemasAsync(app.Logger);

        // Встроенные профили распознавания (issue #406) — идемпотентно; правленые пользователем не трогает.
        // Объявления — ядра и ВСЕХ модулей сборки (issue #1075): профиль выключенного модуля лежит в
        // базе и не предлагается.
        await BHS.CRG.Infrastructure.Recognition.RecognitionProfileSeeder.SeedAsync(
            db, scope.ServiceProvider.GetRequiredService<BHS.CRG.Application.Recognition.RecognitionProfileCatalog>());

        // Системный профиль печати (issue #1454) — создать, если нет, и только: заводские параметры
        // при старте не пересеваются, иначе выпуск менял бы раскладку видов без решения администратора.
        await BHS.CRG.Infrastructure.Renditions.RenditionLayoutProfileSeeder.SeedAsync(db);

        // Секреты интеграций до 0.92.0 лежали в БД открытым текстом. Перешифровываем оставшиеся —
        // идемпотентно: уже зашифрованные пропускаются, второй прогон работы не находит.
        var protectedCount = await scope.ServiceProvider
            .GetRequiredService<IntegrationSettingsService>().ProtectStoredSecretsAsync();
        if (protectedCount > 0)
            app.Logger.LogInformation("Секретов настроек интеграций зашифровано при старте: {Count}", protectedCount);

        // Прокси и галки внешних сервисов — в память сразу (issue #936): их читают на каждом запросе, и
        // первый запрос после старта не должен уйти напрямую только потому, что настройки ещё никто не читал.
        await scope.ServiceProvider.GetRequiredService<IIntegrationSettings>().GetEffectiveAsync();

        // Переменные прокси в окружении приложение НЕ использует — и молчать об этом нельзя: администратор,
        // задавший их, ждёт, что они действуют, а отказ пришёл бы диагнозом «сервис недоступен».
        var envProxy = OutboundProxy.EnvironmentVariables.Where(v => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(v))).ToList();
        if (envProxy.Count > 0)
            app.Logger.LogWarning(
                "В окружении заданы {Variables}, но приложение их не использует: прокси для внешних сервисов " +
                "задаётся в «Настройки → Прокси», и действует он только у сервисов с галкой «через прокси»",
                string.Join(", ", envProxy));

        // Разовый перенос размеров изображений из схем типов в значения инстансов (issue #246).
        // Идемпотентно: после первого прогона схемы очищены, карта пустеет — обход не запускается.
        await BHS.CRG.Infrastructure.DataFixups.ImageSizeToInstanceFixup.RunAsync(db);

        // Зависшие фоновые задачи (in-process очередь потеряна при рестарте) — помечаем Failed, чтобы
        // индикатор не «висел» вечно (тот же приём восстановления, что и сид ролей ниже).
        var stuckJobs = await db.Jobs.Where(j => j.Kind != JobKind.OnecNomenclatureRefresh &&
            (j.Status == JobStatus.Queued || j.Status == JobStatus.Running)).ToListAsync();
        foreach (var job in stuckJobs) job.MarkAbandoned();
        if (stuckJobs.Count > 0) await db.SaveChangesAsync();
        using (var onecRecovery = app.Services.CreateScope())
            await onecRecovery.ServiceProvider.GetRequiredService<OnecRefreshRecovery>().ReconcileAsync(stopping);

        // Права, объявленные кодом, — в базу (AUTH-1). ДО ролей: роль ссылается на права, и
        // справочник обязан быть на месте раньше, чем кто-то начнёт их раздавать.
        //
        // ⚠️ Стояло это ниже синхронизации ролей — на двадцать шесть строк позже, — а собственный
        // комментарий утверждал «до ролей» (найдено разбором при подготовке A2a, issue #1072).
        // Вреда не было видно только потому, что RoleSynchronizer читает объявления ПРАВ ИЗ КОДА
        // (PermissionCatalog), а не строки этой таблицы: порядок был неверным, а следствия у него не
        // было. Порядок поправлен раньше, чем оно понадобилось: второй контекст добавляет в старт
        // шаг, а шаг добавляют туда, где порядок соответствует написанному.
        await PermissionSynchronizer.SyncAsync(
            db,
            scope.ServiceProvider.GetRequiredService<PermissionCatalog>(),
            app.Logger);

        // ── Роли + миграция существующих пользователей ──────────────────────────────
        var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
        await RoleSynchronizer.SyncAsync(roleManager, scope.ServiceProvider.GetRequiredService<PermissionCatalog>(), app.Logger);

        // Существующие аккаунты без роли получают Admin (раньше у всех был полный доступ).
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        foreach (var u in userManager.Users.ToList())
            if ((await userManager.GetRolesAsync(u)).Count == 0)
                await userManager.AddToRoleAsync(u, "Admin");

        // Реестр тэгов — СОБИРАЕМ ЗДЕСЬ, а не ждём первого обращения (issue #959). Он singleton, то
        // есть ленивый: без этой строки два объявления одного кода тэга дали бы зелёный старт и 500 на
        // первом запросе списка тэгов — отказ, который обязан останавливать запуск, приходил бы
        // пользователю в редактор схем. Поймано ревью PR #1012: сторож, который не срабатывает, —
        // не сторож.
        _ = scope.ServiceProvider.GetRequiredService<BHS.CRG.Application.Schema.TagCatalog>();

        // Каталог действий журнала — по той же причине и тем же приёмом (задача M2 этапа 2,
        // issue #1069): он собирает объявления модулей и проверяет их, а без этой строки негодное
        // объявление (чужой префикс, два одинаковых кода) дало бы зелёный старт и 500 при первом
        // заходе в журнал — то есть отказ увидел бы читатель журнала, а не тот, кто собирал поставку.
        _ = scope.ServiceProvider.GetRequiredService<BHS.CRG.Api.Activity.ActivityActionCatalog>();

        // Межмодульные контракты — тем же приёмом (plan-22, CORE-34): каталог собирается и проверяется
        // ЗДЕСЬ, из собранного контейнера, — нет реализации у включённого поставщика, два поставщика или
        // чужая регистрация останавливают запуск. Исключение не ловится намеренно.
        var contracts = scope.ServiceProvider.GetRequiredService<BHS.CRG.Api.Modules.ModuleContractCatalog>();
        // Контракты со многими поставщиками — в журнал: признак явный, и каждый такой контракт назван,
        // чтобы он не стал тихой лазейкой для обычного.
        if (contracts.ManyProviders is { Count: > 0 } many)
            app.Logger.LogInformation("Контракты со многими поставщиками: {Contracts}",
                string.Join(", ", many.Select(c => $"«{c.Title}» ({c.Interface.Name})")));
        // Поставщика нет в сборке — законно, но словами: опечатка в коде поставщика иначе выглядела бы как
        // выключенный модуль навсегда.
        foreach (var c in contracts.ProvidersNotInBuild)
            app.Logger.LogWarning(
                "Поставщика «{Provider}» контракта «{Contract}» ({Interface}) нет в этой сборке: потребитель получит «не подключено».",
                c.Declaration.Provider, c.Title, c.Interface.Name);

        // Группы поиска записей — тем же приёмом (shell-05, AUTH-8.2): группа без ключа доступа отвечала бы
        // любому вошедшему, и найти это на первом запросе значит уже отдать записи.
        _ = scope.ServiceProvider.GetRequiredService<BHS.CRG.Api.Search.RecordSearchCatalog>();

        // Потребности модулей в справочниках ядра — тем же приёмом (issue #1101): роль, которой нет в
        // реестре, или тэг чужой роли обязаны остановить запуск, а не прийти отказом в форму счёта.
        var needs = scope.ServiceProvider.GetRequiredService<BHS.CRG.Api.Modules.ModuleNeeds>();

        // А чего из объявленного сейчас нет — словами в журнал. Запуск это не останавливает: роль
        // назначает человек, и на новой установке её законно нет до первой настройки.
        foreach (var unmet in needs.Unmet(
                     scope.ServiceProvider.GetRequiredService<BHS.CRG.Application.Schema.TagCatalog>(),
                     await db.DocumentTypes.AsNoTracking().ToListAsync()))
            app.Logger.LogWarning("Справочник ядра не сопоставлен. {Unmet}", unmet);

        // Объявления системных наборов — ЗДЕСЬ, при старте (ТЗ CORE-24.1, CORE-24.3, issue #965).
        // Реестр поставщиков создаётся на запрос, и проверка в его конструкторе пришла бы отказом в
        // чужой экран, а не остановила бы запуск. Сторож сверяет объявления со справочником прав и
        // реестром модулей — оба собраны на сборке приложения. Исключение не ловится намеренно — набор, который отдавал бы строки всем и
        // молчал бы о том, что отдаёт, обязан остановить выпуск, а не открыться у заказчика.
        SystemDataSetDeclarations.Validate(scope.ServiceProvider);

        // Прогрев плагинов: HTTP-плагины отдают схемы только по запросу (GET /schemas) — best-effort.
        await scope.ServiceProvider.GetRequiredService<IPluginHost>().WarmUpAsync();

        // Первичная инициализация включённых модулей — после миграций и сидов ядра: модуль вправе
        // рассчитывать, что схема базы и справочники ядра на месте.
        await scope.ServiceProvider.InitializeAppModulesAsync();

        // Такты модулей (work-08, ТЗ WORK-41): объявление проверено при сборке каталога, а есть ли у
        // операции такта обработчик — видно только здесь, в области служб (обработчики scoped). Такт
        // без обработчика отказывал бы на каждом сроке уведомлением — запуск обязан остановиться.
        // Обработчики разрешаются, только если такты есть: без тактов проверять нечего, а создавать
        // при каждом старте все обработчики всех модулей незачем.
        var ticks = scope.ServiceProvider.GetRequiredService<BHS.CRG.Api.Modules.ModuleTickCatalog>();
        if (ticks.All.Count > 0)
            ticks.EnsureHandled(scope.ServiceProvider.GetServices<BHS.CRG.Modules.Ports.IModuleJobHandler>());

        // Обработчики смены настроек модулей (E2, issue #1100): сторож — до любой смены, а выравнивание чинит
        // смену, сорвавшуюся между фиксацией модуля и фиксацией ядра. Сторож останавливает запуск: обработчик
        // забытой настройки не позвали бы никогда, и запертые счета остались бы без книги. Выравнивание — нет:
        // несведённый счёт оно называет в журнале приложения, а его следующая запись откажет с причиной.
        BHS.CRG.Api.Modules.ModuleSettingWriter.Validate(
            scope.ServiceProvider.GetServices<BHS.CRG.Modules.Settings.IModuleSettingChange>(),
            scope.ServiceProvider.GetRequiredService<BHS.CRG.Modules.Settings.ModuleSettingCatalog>(),
            scope.ServiceProvider.GetRequiredService<ModuleRegistry>());
        await scope.ServiceProvider.GetRequiredService<BHS.CRG.Api.Modules.ModuleSettingWriter>().AlignAllAsync();

        // Типы, объявленные модулями, — в схемы (issue #958). ПОСЛЕ инициализации: модуль вправе
        // завести к этому моменту свои справочники, на которые скелет ссылается. Исключение отсюда не
        // ловится намеренно: расхождение объявления с базой обязано останавливать старт, а не
        // оставлять систему работать с типом, в котором код модуля не найдёт своих полей.
        await scope.ServiceProvider.ProjectModuleTypesAsync();
        await scope.ServiceProvider.SeedModulePrintTemplatesAsync();

        // Состав модулей — в журнал действий (ТЗ CORE-28), если он изменился с прошлого запуска.
        // После инициализации: записывать «включён модуль», который не смог подняться, значит
        // оставить в журнале утверждение, опровергнутое соседней строкой лога.
        await BHS.CRG.Api.Activity.ModuleCompositionJournal.RecordIfChangedAsync(
            scope.ServiceProvider.GetRequiredService<IActivityLog>(),
            scope.ServiceProvider.GetRequiredService<ModuleRegistry>(),
            scope.ServiceProvider.GetRequiredService<BHS.CRG.Infrastructure.Updates.ServiceStateStore>());
        await DatabaseStartupLock.VerifyAsync(startupLock, stopping);
    }
    }
}
