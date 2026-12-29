using BHS.CRG.Api.Auth;
using BHS.CRG.Application.Catalog;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Generation;
using BHS.CRG.Application.Templates;
using BHS.CRG.Infrastructure.Templates;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Application.Resolution;
using BHS.CRG.Application.Settings;
using BHS.CRG.Infrastructure.Recognition;
using BHS.CRG.Infrastructure.Settings;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.DataSets;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Templates;
using BHS.CRG.Infrastructure.Backup;
using BHS.CRG.Infrastructure.DataSets;
using BHS.CRG.Infrastructure.Generation;
using BHS.CRG.Infrastructure.Http;
using BHS.CRG.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static BHS.CRG.Api.Configuration.OutboundClients;

namespace BHS.CRG.Api.Configuration;

/// <summary>
/// Корень композиции, часть 2 — предметные службы: Mediator, репозитории, копии и обслуживание,
/// прикладные службы генерации, распознавания, настроек и почты (issue #1030).
/// </summary>
internal static class DomainRegistration
{
    /// <summary>Mediator и репозитории доменных сущностей.</summary>
    internal static void AddMediatorAndRepositories(this WebApplicationBuilder builder)
    {
    // ── Mediator ───────────────────────────────────────────────────────────────────
    // Генератор установлен только в Api. Обработчики используют scoped DbContext:
    // Singleton по умолчанию здесь недопустим (core-mediator-migration, issue #1406).
    builder.Services.AddMediator(options =>
    {
        options.ServiceLifetime = ServiceLifetime.Scoped;
        options.Assemblies = [typeof(CatalogHandlers)];
    });

    // ── Repositories ──────────────────────────────────────────────────────────────
    builder.Services.AddScoped<IRepository<CatalogEntity>, Repository<CatalogEntity>>();
    builder.Services.AddScoped<IRepository<DataSetBinding>, Repository<DataSetBinding>>();
    builder.Services.AddScoped<IRepository<DataSetSource>, Repository<DataSetSource>>();
    builder.Services.AddScoped<IEffectiveDataSetBindingReader, EffectiveDataSetBindingReader>();
    builder.Services.AddScoped<IRepository<PrimitiveType>, Repository<PrimitiveType>>();
    builder.Services.AddScoped<IRepository<EnumType>, Repository<EnumType>>();
    builder.Services.AddScoped<IRepository<BHS.CRG.Domain.Recognition.RecognitionProfile>, Repository<BHS.CRG.Domain.Recognition.RecognitionProfile>>();
    builder.Services.AddScoped<IDocumentTypeRepository, DocumentTypeRepository>();
    builder.Services.AddScoped<IRepository<DocumentType>>(sp => sp.GetRequiredService<IDocumentTypeRepository>());
    builder.Services.AddScoped<IUnitCatalogWritePermission, UnitCatalogWritePermission>();
    builder.Services.AddScoped<UnitCatalogWrites>();
    builder.Services.AddScoped<IRepository<Construction>, ConstructionRepository>();
    builder.Services.AddScoped<IRepository<Section>, Repository<Section>>();
    builder.Services.AddScoped<IRepository<WorkPlanItem>, Repository<WorkPlanItem>>();
    builder.Services.AddScoped<IRepository<DocumentSet>, DocumentSetRepository>();
    // План по документам (issue #796): строки живут на комплекте, уровни выше считаются.
    builder.Services.AddScoped<IRepository<DocumentSetPlanItem>, Repository<DocumentSetPlanItem>>();
    builder.Services.AddScoped<DomainObjectRepository>();
    builder.Services.AddScoped<IRepository<BHS.CRG.Domain.Objects.DomainObject>>(sp => sp.GetRequiredService<DomainObjectRepository>());
    builder.Services.AddScoped<IDomainObjectRepository>(sp => sp.GetRequiredService<DomainObjectRepository>());
    builder.Services.AddScoped<IDocumentReferenceSourceReader>(sp => sp.GetRequiredService<DomainObjectRepository>());
    builder.Services.AddScoped<IRepository<Template>, Repository<Template>>();
    builder.Services.AddScoped<IRepository<TemplateAsset>, Repository<TemplateAsset>>();
    builder.Services.AddScoped<BHS.CRG.Application.Templates.IDocumentTemplateInvalidator,
        BHS.CRG.Application.Templates.DocumentTemplateInvalidator>();
    builder.Services.AddScoped<BHS.CRG.Application.Templates.ITemplateVersionWriter,
        BHS.CRG.Infrastructure.Persistence.TemplateVersionWriter>();
    builder.Services.AddScoped<BHS.CRG.Application.Templates.ITemplateNames,
        BHS.CRG.Infrastructure.Persistence.TemplateNames>();
    builder.Services.AddScoped<BHS.CRG.Application.Templates.ITypeTemplates,
        BHS.CRG.Infrastructure.Persistence.TypeTemplates>();
    // «Недавние» Главной (CORE-25.3): отметка открытия — адресу, перенос отметок — удалению версии шаблона
    // (shell-09, Р-5). Один экземпляр на запрос: перенос ложится в ту же единицу работы, что удаление.
    builder.Services.AddScoped<BHS.CRG.Api.Endpoints.Account.RecentRecords>();
    builder.Services.AddScoped<BHS.CRG.Application.Recent.IRecentRecords>(
        sp => sp.GetRequiredService<BHS.CRG.Api.Endpoints.Account.RecentRecords>());
    builder.Services.AddScoped<IRepository<GeneratedFile>, Repository<GeneratedFile>>();

    // Сверка на непротиворечивость (issue #433).
    builder.Services.AddScoped<IRepository<BHS.CRG.Domain.Reconciliation.ReconciliationDefinition>,
        Repository<BHS.CRG.Domain.Reconciliation.ReconciliationDefinition>>();
    builder.Services.AddScoped<IRepository<BHS.CRG.Domain.Reconciliation.ReconciliationRun>,
        Repository<BHS.CRG.Domain.Reconciliation.ReconciliationRun>>();
    builder.Services.AddScoped<IRepository<BHS.CRG.Domain.Reconciliation.ReconciliationFinding>,
        Repository<BHS.CRG.Domain.Reconciliation.ReconciliationFinding>>();
    builder.Services.AddScoped<IRepository<BHS.CRG.Domain.Reconciliation.ReconciliationDecision>,
        Repository<BHS.CRG.Domain.Reconciliation.ReconciliationDecision>>();
    builder.Services.AddScoped<IRepository<BHS.CRG.Domain.Reconciliation.AgentObservation>,
        Repository<BHS.CRG.Domain.Reconciliation.AgentObservation>>();
    builder.Services.AddScoped<IRepository<BHS.CRG.Domain.Reconciliation.ReconciliationAlias>,
        Repository<BHS.CRG.Domain.Reconciliation.ReconciliationAlias>>();
    builder.Services.AddScoped<IRepository<DocumentSetOutput>, Repository<DocumentSetOutput>>();
    builder.Services.AddScoped<IRepository<TypstUserLib>, Repository<TypstUserLib>>();
    builder.Services.AddScoped<IRepository<TypstUserLibFile>, Repository<TypstUserLibFile>>();
    builder.Services.AddScoped<IRepository<QualityDocument>, Repository<QualityDocument>>();
    builder.Services.AddScoped<IRepository<MaterialQualityLink>, Repository<MaterialQualityLink>>();
    builder.Services.AddScoped<IMaterialQualityLinkPresence, MaterialQualityLinkPresence>();
    builder.Services.AddScoped<MaterialLinkHistory>();
    builder.Services.AddScoped<BHS.CRG.Application.QualityDocs.IMaterialLinkHistory>(
        sp => sp.GetRequiredService<MaterialLinkHistory>());
    builder.Services.AddScoped<IRepository<QualityAuditRun>, Repository<QualityAuditRun>>();
    }

    /// <summary>Сообщения об ошибках, резервные копии и задачи обслуживания.</summary>
    internal static void AddSupportBackupAndMaintenance(this WebApplicationBuilder builder)
    {
        var cfg = builder.Configuration;
    // ── Сообщения об ошибках (issue #834) ────────────────────────────────────────
    builder.Services.AddScoped<BHS.CRG.Application.Support.IBugReportService,
        BHS.CRG.Infrastructure.Support.BugReportService>();
    RouteVia(builder.Services.AddHttpClient<BHS.CRG.Infrastructure.Support.GithubIssueClient>()
        .ConfigureHttpClient(c => c.Timeout = BHS.CRG.Infrastructure.Support.GithubIssueClient.Timeout), OutboundService.Github);

    // ── Backup ────────────────────────────────────────────────────────────────────
    builder.Services.AddScoped<BackupService>();
    // Схемы модулей в копии (issue #1073). Реализация — в корне композиции, а не в инфраструктуре:
    // состав схемы знает контекст модуля, а на контракты модулей инфраструктура ссылаться не может
    // (обратная ссылка сделала бы её модулем в смысле ModuleBoundaryTests).
    builder.Services.AddScoped<BHS.CRG.Application.Backup.IModuleSchemaBackup,
        BHS.CRG.Api.Modules.ModuleSchemaBackup>();
    // Шаги старта после восстановления (issue #1400): проекция типов модулей — тем же приёмом, в корне
    // композиции.
    builder.Services.AddScoped<BHS.CRG.Application.Backup.IRestoreAftercare,
        BHS.CRG.Api.Modules.ModuleTypesRestoreAftercare>();
    builder.Services.AddSingleton<BHS.CRG.Infrastructure.Backup.BackupFileStore>();
    builder.Services.AddScoped<BHS.CRG.Infrastructure.Backup.BackupJobRunner>();
    // Плановое копирование (issue #832): служба ставит ту же задачу, что и кнопка в интерфейсе, —
    // одна дорога снятия копии на систему.
    //
    // Выключатель нужен ровно одному потребителю — тестовому хосту, который поднимает приложение
    // целиком, вместе с фоновыми службами. Расписание включено по умолчанию, и через две минуты
    // прогона служба сняла бы копию ТЕСТОВОЙ базы в каталог рядом с исходниками: гигабайты мусора,
    // чтение базы под чужим TRUNCATE и записи в notifications посреди чужого теста. В поставке эту
    // переменную не задают — расписанием управляет администратор из интерфейса.
    // Часы службы — TimeProvider (issue #1468): иначе срок по поясу компании проверялся бы только
    // ожиданием ночи. TryAdd — та же регистрация есть у портов модулей; от неё служба ядра не зависит.
    builder.Services.TryAddSingleton(TimeProvider.System);
    if (cfg.GetValue("Backup:SchedulerEnabled", true))
        builder.Services.AddHostedService<BHS.CRG.Infrastructure.Backup.BackupScheduleService>();
    builder.Services.AddScoped<BHS.CRG.Infrastructure.Maintenance.ImageBlobMigration>();
    builder.Services.AddScoped<BHS.CRG.Infrastructure.Maintenance.MaterialLabelBackfill>();
    builder.Services.AddScoped<BHS.CRG.Infrastructure.Maintenance.OrphanObjectCleanup>();
    builder.Services.AddScoped<BHS.CRG.Infrastructure.Maintenance.LiveBlobPathScan>();
    builder.Services.AddScoped<BHS.CRG.Infrastructure.Maintenance.OrphanBlobCleanup>();

    // ── Снимок данных для внешних потребителей + MCP (issue #415) ─────────────────
    builder.Services.AddScoped<BHS.CRG.Application.DataSnapshots.IDataSnapshotService,
        BHS.CRG.Infrastructure.DataSets.DataSnapshotService>();
    builder.Services.AddScoped<BHS.CRG.Application.DataSnapshots.IDomainSnapshotService,
        BHS.CRG.Infrastructure.Generation.DomainSnapshotService>();
    }

    /// <summary>
    /// Прикладные службы: разрешение сущностей, генерация, распознавание, настройки, почта.
    /// </summary>
    internal static void AddApplicationServices(this WebApplicationBuilder builder)
    {
    // MCP-инструментам домена нужен ClaimsPrincipal (act-as-user): агент работает от имени пользователя.
    builder.Services.AddHttpContextAccessor();
    // MCP-сервер: ВТОРОЙ тонкий адаптер над тем же ядром, in-process с API — переиспользует ту же
    // аутентификацию, DI и scoping DbContext. Меняющие инструменты есть — их перечень и пометки
    // (ReadOnly, Destructive) ведёт McpToolContractTests, а классы ниже сторожа берут из этой регистрации.
    builder.Services
        .AddMcpServer(o =>
        {
            o.ServerInfo = new() { Name = "bhs-crg", Version = BHS.CRG.Api.Mcp.McpContract.ServerVersion };
            o.ServerInstructions = BHS.CRG.Api.Mcp.McpContract.Instructions;
        })
        // Без сессий (issue #599). Сессия жила в памяти процесса, и первый вызов после паузы регулярно
        // получал 404 «Session not found»: клиент вынужден был закладывать слепой ретрай, а для
        // неидемпотентного вызова это небезопасно. Каждый запрос теперь самодостаточен — терять нечего.
        //
        // Плата: сервер не может слать клиенту сообщения по своей инициативе (sampling, elicitation,
        // подписки на ресурсы) и не поднимает legacy /sse. Мы ничем из этого не пользуемся: сервер здесь
        // отвечает на вопросы и не задаёт своих.
        .WithHttpTransport(o => o.Stateless = true)
        // Ворота инструментов (issue #948, ТЗ AUTH-12.1). Адрес /mcp один на все инструменты, и
        // потребовать на нём можно только «пользователь вошёл» — значит, права стоят ВНУТРИ, у каждого
        // инструмента (McpGates). Этот вызов включает разбор их политик: список собирается по правам
        // спрашивающего, а прямой вызов недоступного инструмента получает отказ, а не пустой результат.
        //
        // ⚠️ Забыть эту строку — не тихая беда, и это проверено её снятием: без неё сервер отказывается
        // перечислять инструменты ВООБЩЕ («An error occurred» на tools/list), то есть MCP перестаёт
        // работать целиком, а не открывается всем. Из двух исходов этот несравнимо лучше — потому и
        // записан: следующий, кто увидит здесь лишний вызов, не станет его убирать «на пробу».
        .AddAuthorizationFilters()
        // Журнал действий агента (issue #1336, ТЗ CORE-23, CORE-28): удавшийся вызов меняющего инструмента
        // пишет одну запись с каналом mcp. Фильтром — одно место на все инструменты; новый инструмент
        // журнал не «забудет», и сторож McpToolJournalTests берёт перечень из регистрации.
        .WithRequestFilters(f => f.AddCallToolFilter(BHS.CRG.Api.Mcp.McpToolJournal.Filter))
        // Кодировщик передаётся каждой регистрации: домен русскоязычный, а по умолчанию System.Text.Json
        // раздувает кириллицу в \uXXXX вчетверо и упирает ответы в лимит клиента (#576, McpSerialization).
        .WithTools<BHS.CRG.Api.Mcp.DataSnapshotTools>(BHS.CRG.Api.Mcp.McpSerialization.ToolOptions)
        .WithTools<BHS.CRG.Api.Mcp.DomainSnapshotTools>(BHS.CRG.Api.Mcp.McpSerialization.ToolOptions)
        .WithTools<BHS.CRG.Api.Mcp.DocumentActionTools>(BHS.CRG.Api.Mcp.McpSerialization.ToolOptions)
        .WithTools<BHS.CRG.Api.Mcp.ObservationTools>(BHS.CRG.Api.Mcp.McpSerialization.ToolOptions)
        .WithTools<BHS.CRG.Api.Mcp.ReconciliationTools>(BHS.CRG.Api.Mcp.McpSerialization.ToolOptions)
        .WithTools<BHS.CRG.Api.Mcp.JobTools>(BHS.CRG.Api.Mcp.McpSerialization.ToolOptions)
        .WithTools<BHS.CRG.Api.Mcp.OperationTools>(BHS.CRG.Api.Mcp.McpSerialization.ToolOptions)
        // Ресурсы сериализуем сами (McpJsonResource) — SDK принимает от них уже готовый текст.
        .WithResources<BHS.CRG.Api.Mcp.DataSnapshotResources>()
        .WithResources<BHS.CRG.Api.Mcp.DomainSnapshotResources>()
        .WithPrompts<BHS.CRG.Api.Mcp.ReconciliationPrompts>(BHS.CRG.Api.Mcp.McpSerialization.ToolOptions)
        // Шаблоны уезжают в resources/templates/list; здесь — реальные объекты для прикрепления (#427).
        .WithListResourcesHandler(BHS.CRG.Api.Mcp.McpResourceCatalog.ListAsync);

    // ── Профили распознавания (issue #406) ────────────────────────────────────────
    builder.Services.AddScoped<BHS.CRG.Application.Recognition.IRecognitionProfileProvider,
        BHS.CRG.Infrastructure.Recognition.RecognitionProfileProvider>();

    // ── Generation ────────────────────────────────────────────────────────────────
    builder.Services.AddSingleton<BHS.CRG.Application.Generation.IExpressionEvaluator,
        BHS.CRG.Infrastructure.Generation.JintExpressionEvaluator>();
    builder.Services.AddScoped<IEntityResolver, EntityResolver>();

    // Сверка на непротиворечивость (issue #431): арифметику считает код, ИИ в пути сравнения нет.
    builder.Services.AddScoped<BHS.CRG.Application.Reconciliation.IReconciliationRunner,
        BHS.CRG.Infrastructure.Reconciliation.ReconciliationRunner>();
    builder.Services.AddScoped<BHS.CRG.Application.Reconciliation.IProblemAttribution,
        BHS.CRG.Infrastructure.Reconciliation.ProblemAttributionService>();
    builder.Services.AddScoped<BHS.CRG.Application.Documents.ILevelProfileService, BHS.CRG.Infrastructure.Generation.LevelProfileService>();
    // Спуск «уровень → комплекты поддерева» (issue #625): слою приложения нужен через контракт —
    // AppDbContext ему недоступен, а копия обхода была у него своя.
    builder.Services.AddScoped<BHS.CRG.Application.Common.IScopeSubtree, BHS.CRG.Infrastructure.Common.ScopeSubtreeService>();
    builder.Services.AddScoped<BHS.CRG.Application.Common.IScopeChildren, BHS.CRG.Application.Common.ScopeChildren>();
    builder.Services.AddScoped<BHS.CRG.Application.Objects.IScopeCascade, BHS.CRG.Application.Objects.ScopeCascade>();
    builder.Services.AddScoped<BHS.CRG.Application.Objects.IReferenceIndex,
        BHS.CRG.Infrastructure.Persistence.ReferenceIndex>();
    // Признак архива записи справочника (issue #1185): единственный писатель колонки.
    builder.Services.AddScoped<BHS.CRG.Application.Objects.IRecordArchive,
        BHS.CRG.Infrastructure.Persistence.RecordArchive>();
    // Заведение записи справочника по названию и одному значению (issue #1077) — для порта модулей.
    builder.Services.AddScoped<BHS.CRG.Application.Documents.ICatalogIntake,
        BHS.CRG.Infrastructure.Documents.CatalogIntakeService>();
    // Загрузчик записей сверки — один на шаг «Новая позиция» и подбор для строки бумаги (issue #1514).
    builder.Services.AddScoped<BHS.CRG.Application.Documents.ISimilarityRecordsLoader,
        BHS.CRG.Infrastructure.Documents.SimilarityRecordsLoader>();
    // Создание позиции номенклатуры коротким окном и поиск похожих (issue #1079).
    builder.Services.AddScoped<BHS.CRG.Application.Documents.INomenclatureIntake,
        BHS.CRG.Infrastructure.Documents.NomenclatureIntakeService>();
    // Держатели записей ядра в данных модулей (issue #1094). Регистрируются всегда, а не модулем:
    // спрашивать надо и о выключенном модуле, и о схеме, чьего модуля в сборке нет.
    builder.Services.AddScoped<BHS.CRG.Infrastructure.Persistence.ModuleReferenceScan>();
    // Окно подсказок поля (issue #1530): узкий порт, а не часть репозитория объектов — форма запроса
    // здесь часть решения.
    builder.Services.AddScoped<BHS.CRG.Application.Objects.FieldSuggestions.IFieldSuggestionReader,
        BHS.CRG.Infrastructure.Persistence.FieldSuggestionReader>();
    builder.Services.AddScoped<BHS.CRG.Infrastructure.Persistence.ModuleLostReferenceScan>();
    builder.Services.AddScoped<BHS.CRG.Application.Objects.IRecordHolders,
        BHS.CRG.Api.Modules.ModuleRecordHolders>();
    builder.Services.AddScoped<IMetadataExtractor, MetadataExtractor>();
    builder.Services.AddScoped<IDataSetResolver, DataSetResolver>();
    builder.Services.AddScoped<IObjectResolver, ObjectResolver>();
    builder.Services.AddScoped<IQualityLinkResolver, QualityLinkResolver>();
    // Сборка контекста генерации — одна на генерацию, предпросмотр, проверку и отладочный пакет
    // (change core-generation-input-one-path, D1).
    builder.Services.AddScoped<BHS.CRG.Application.Generation.IGenerationContextBuilder,
        BHS.CRG.Application.Generation.GenerationContextBuilder>();
    builder.Services.AddScoped<BHS.CRG.Application.Generation.IGenerationRequestBuilder,
        BHS.CRG.Application.Generation.GenerationRequestBuilder>();
    // Проверка резолва экземпляра как СЕРВИС, а не только запрос Mediator: пакетным вызывающим нужно
    // читать справочники схемы один раз на прогон, а не на документ (issue #628).
    builder.Services.AddScoped<BHS.CRG.Application.Generation.IInstanceResolutionValidator,
        BHS.CRG.Application.Generation.InstanceResolutionValidator>();
    builder.Services.AddScoped<BHS.CRG.Application.QualityDocs.IQualitySetAuditRunner,
        BHS.CRG.Application.QualityDocs.QualitySetAuditRunner>();
    builder.Services.AddScoped<ITemplateAssetResolver, TemplateAssetResolver>();
    // Сроки ответа — константами на самих движках (issue #797): движок называет своё число
    // пользователю в сообщении о таймауте, и число из регистрации разъехалось бы с текстом.
    RouteVia(builder.Services.AddHttpClient<AnthropicRecognizerEngine>().ConfigureHttpClient(c => c.Timeout = AnthropicRecognizerEngine.Timeout), OutboundService.Anthropic);
    RouteVia(builder.Services.AddHttpClient<GeminiRecognizerEngine>().ConfigureHttpClient(c => c.Timeout = GeminiRecognizerEngine.Timeout), OutboundService.Gemini);
    RouteVia(builder.Services.AddHttpClient<OllamaRecognizerEngine>().ConfigureHttpClient(c => c.Timeout = OllamaRecognizerEngine.Timeout), OutboundService.Ollama);
    builder.Services.AddScoped<IRecognizerEngine>(sp => sp.GetRequiredService<AnthropicRecognizerEngine>());
    builder.Services.AddScoped<IRecognizerEngine>(sp => sp.GetRequiredService<GeminiRecognizerEngine>());
    builder.Services.AddScoped<IRecognizerEngine>(sp => sp.GetRequiredService<OllamaRecognizerEngine>());
    // Отбор движков — один на цепочку и на предполётную проверку (issue #801): разъехавшись, они дали
    // бы задачу, которую разрешили поставить и тут же отказались выполнять.
    builder.Services.AddScoped<RecognitionEngineSelector>();
    builder.Services.AddScoped<IDocumentRecognizer, ChainDocumentRecognizer>();
    builder.Services.AddScoped<BHS.CRG.Application.QualityDocs.IRecognitionPreflight, RecognitionPreflight>();
    builder.Services.AddMemoryCache();
    builder.Services.AddSingleton<SettingsSecretProtector>();
    builder.Services.AddScoped<IntegrationSettingsService>();
    builder.Services.AddScoped<IIntegrationSettings>(sp => sp.GetRequiredService<IntegrationSettingsService>());
    // Предпочтения пользователя на сервере (issue #953, ТЗ CORE-25.3): тема и язык переживают смену
    // компьютера, потому что лежат не в браузере.
    builder.Services.AddScoped<BHS.CRG.Application.Settings.IUserSettingsStore,
        BHS.CRG.Infrastructure.Settings.UserSettingsStore>();
    // Настройки экземпляра (issue #960, ТЗ CORE-25.3): часовой пояс компании — умолчание для строек.
    builder.Services.AddScoped<BHS.CRG.Application.Settings.IAppSettingsStore,
        BHS.CRG.Infrastructure.Settings.AppSettingsStore>();
    // Название и логотип экземпляра (issue #967, ТЗ CORE-25.1): логотип живёт системным ассетом
    // шаблонов, поэтому служба знает и о настройках, и о хранилище.
    builder.Services.AddScoped<BHS.CRG.Application.Branding.IBrandingService,
        BHS.CRG.Infrastructure.Branding.BrandingService>();
    // Значки вкладки и приложения из логотипа (issue #1315). Синглтоны: построенный набор живёт в
    // памяти процесса, один на всех, а растеризатор состояния не имеет.
    builder.Services.AddSingleton<BHS.CRG.Infrastructure.Branding.ILogoRasterizer,
        BHS.CRG.Infrastructure.Branding.TypstLogoRasterizer>();
    builder.Services.AddSingleton<BHS.CRG.Infrastructure.Branding.BrandIconStore>();
    // Каталог моделей движков (issue #799). Сам он без состояния — кэш ответов живёт в IMemoryCache,
    // то есть переживает запрос, а HTTP-клиент берётся у фабрики, как у движков распознавания.
    // Клиентов у каталога три — по одному на движок: он спрашивает и Gemini, и Anthropic, и Ollama, а
    // прокси выбирается по сервису, не по адресу (issue #936).
    foreach (var service in new[] { OutboundService.Gemini, OutboundService.Anthropic, OutboundService.Ollama })
        RouteVia(builder.Services.AddHttpClient(OutboundProxy.ClientName(BHS.CRG.Infrastructure.Settings.RecognitionModelCatalog.ClientPurpose, service))
            .ConfigureHttpClient(c => c.Timeout = BHS.CRG.Infrastructure.Settings.RecognitionModelCatalog.Timeout), service);
    builder.Services.AddScoped<BHS.CRG.Infrastructure.Settings.RecognitionModelCatalog>();
    builder.Services.AddScoped<BHS.CRG.Application.Settings.IRecognitionModelCatalog>(
        sp => sp.GetRequiredService<BHS.CRG.Infrastructure.Settings.RecognitionModelCatalog>());
    builder.Services.AddScoped<BHS.CRG.Application.Email.IEmailSender, BHS.CRG.Infrastructure.Email.MailKitEmailSender>();
    builder.Services.AddScoped<BHS.CRG.Infrastructure.Email.AccountEmailService>();
    builder.Services.AddScoped<RefreshTokenService>();
    // Связь «учётная запись → сотрудник» (ТЗ WORK-47, change work-01): запись и носители — одна база ядра.
    builder.Services.AddScoped<BHS.CRG.Api.Endpoints.Core.EmployeeAccountLinks>();
    builder.Services.AddScoped<BHS.CRG.Api.Endpoints.Core.EmployeeAccountReads>();
    }
}
