using System.Text.RegularExpressions;
using BHS.CRG.Tests.Common;

namespace BHS.CRG.Tests.Configuration;

/// <summary>
/// Отказ, адресованный пользователю, бросается доменным типом — и никак иначе (issue #691).
///
/// Тест написан против дрейфа, а не ради нынешнего состава. Написать
/// <c>throw new ArgumentException("Укажите название")</c> по-прежнему можно, и компилятор не
/// возразит; изменится только результат — пользователь увидит «Внутренняя ошибка сервера»
/// вместо подсказки. Это не падение и не исключение в логе: отказ просто станет невнятным, и
/// заметят это не скоро.
///
/// Обратная сторона правила — та, ради которой всё затевалось: framework-типы бросают ещё и
/// Npgsql, SDK хранилища, Jint и разбор CIDR, и их сообщения называют хост, базу, бакет и путь.
/// Пока наши отказы неотличимы от чужих по типу, выбор «показать или скрыть» сделать нечем.
///
/// Приём тот же, что у <see cref="Integration.FixtureResetCoverageTests" />: связать «написал
/// отказ» с «прими решение», пока решение ещё дёшево.
/// </summary>
public class DomainExceptionPolicyTests
{
    /// <summary>Проекты, где живут отказы пользователю. Api сюда не входит: см. <see cref="ApiOnly" />.</summary>
    private static readonly string[] Projects =
        // Без проекта контрактов — единственное место, где он вынут из общего отбора. Доменного отказа
        // там бросить НЕЧЕМ: на домен контракты не ссылаются (ModuleBoundaryTests), и каждый отказ в них
        // по устройству framework-типом. Почти все — отказы объявления модуля на старте.
        [.. SolutionModules.WithCore("BHS.CRG.Domain", "BHS.CRG.Application", "BHS.CRG.Infrastructure")
            .Where(p => p != SolutionModules.ContractsProject)];

    // \s+ между словами, а не пробел: длинный throw переносят на следующую строку, и построчная
    // проверка такой пропустила бы — то есть обойти правило можно было бы, просто нажав Enter.
    private static readonly Regex FrameworkThrow = new(
        @"\bthrow\s+new\s+(ArgumentException|ArgumentNullException|ArgumentOutOfRangeException|KeyNotFoundException|InvalidOperationException|NotSupportedException)\b",
        RegexOptions.Compiled | RegexOptions.Singleline);

    /// <summary>
    /// Внутренние инварианты и отказы конфигурации: их текст пользователю не адресован, и уходить он
    /// должен в лог, а не на экран. Добавляя строку, вы принимаете решение — именно этого тест и
    /// добивается.
    /// </summary>
    private static readonly Dictionary<string, string> DeliberatelyFramework = new()
    {
        ["BHS.CRG.Modules.Plan/GrandSmeta/GrandSmetaSchemas.cs"] = "нет ресурса XSD в сборке модуля (plan-05): сборка собрана без схем — сбой поставки, а не отказ человеку",
        ["BHS.CRG.Modules.Plan/Import/EstimateRowMatching.cs"] = "сопоставление строк вернуло не столько строк, сколько получило (plan-07): промах реализации IEstimateRowMatcher (plan-08), а не отказ человеку",
        ["BHS.CRG.Modules.Plan/Data/EstimateAttachment.cs"] = "приложение из импорта без сметы (plan-11): EstimateAttach отказывает раньше по EstimateImport.NotAttachable — промах кода принятия, а не отказ человеку",
        ["BHS.CRG.Modules.Plan/Data/EstimateRevision.cs"] = "фиксация редакции без вида или названия производной (plan-06): промах кода КП и графика, который фиксирует, — человек фиксацию не зовёт",
        ["BHS.CRG.Modules.Plan/Data/EstimateModel.cs"] =
            "FieldText обозначает SQL-функцию PostgreSQL (Plan-28). Вызов тела в CLR означает ошибку построения запроса.",
        ["BHS.CRG.Modules.Plan/Exchange/PlanProgressContribution.cs"] =
            "свой IPlannedWorks отказал в объёмах после проверки plan.estimate.read (Plan-25): нарушен договор провайдера; штатный отказ читателю возвращается состоянием hidden",
        ["BHS.CRG.Modules.Plan/Schedules/ScheduleFacts.cs"] =
            "IActualWorks отказал как системе в авторизованном чтении графика (Plan-25): нарушен договор параметра доступа; выключенный модуль и отсутствие права уже возвращаются состояниями",
        ["BHS.CRG.Modules.Work/Labor/LaborAnalytics.cs"] =
            "IPlannedWorks не отдал нормы с разрешённым правом (Work-28): нарушение договора поставщика; штатный отказ уже возвращается состоянием hidden",
        ["BHS.CRG.Modules.Work/Data/WorkPlanItemLink.cs"] = "порт перечня не ответил по ключу ни позицией, ни отказом (work-13): нарушение договора порта, а не ошибка запроса — 500 и журнал, а не 400 человеку",
        ["BHS.CRG.Modules.Work/Data/ReportReads.cs"] = "чтение черновиков с истёкшим окном с параметром доступа не системы (work-15): его зовёт только автоподача, человеку адреса к нему нет — промах кода, а не отказ человеку",
        ["BHS.CRG.Modules.Work/Data/WorkDbContext.cs"] = "версия назначения у строки без отслеживания и замок стройки вне транзакции (work-11): промах кода адреса назначений, а не отказ человеку — оба ловят тесты назначений",
        ["BHS.CRG.Modules.Work/Endpoints/AccountStateDto.cs"] = "порт сотрудников отдал состояние связи, которого перевод не знает (work-29): дефект модуля, ловит AccountStateDtoTests до выпуска — молчаливое «нет связи» вместо него выдало бы «не знаем» за «пусто», а человеку тут сказать нечего",
        ["BHS.CRG.Modules.Costs/Search/CostsRecordSearch.cs"] = "ядро спросило группу поиска, которой модуль не объявлял (shell-05): группы службе поиска называет каталог, собранный из объявления модуля, а неизвестную группу запроса адрес отклоняет своим 400 раньше — промах кода ядра, а не отказ человеку",
        ["BHS.CRG.Modules.Costs/Data/InvoiceLine.cs"] = "бумажная сумма строки не в поле своего режима НДС (issue #1497): промах кода, звавшего досчёт, — человеку тот же запрет раньше называет разбор запроса (InvoiceLineRequests.Complete) своим 400",
        ["BHS.CRG.Modules.Costs/Data/InvoiceDuplicateLock.cs"] = "замок проверки дублей запрошен вне транзакции — ошибка пути записи, а не отказ пользователю",
        ["BHS.CRG.Modules.Costs/Data/PurchaseRequestModel.cs"] = "замок заявки запрошен вне транзакции — ошибка пути записи; проверка не даёт снять замок до записи ссылки",
        ["BHS.CRG.Domain/Storage/BlobRegistryEntry.cs"] = "негодный владелец файла (пустой, «любой», длиннее предела, ТЗ CORE-37.2): промах кода, кладущего файл, — владельца называет порт или служба, а не человек",
        ["BHS.CRG.Infrastructure/Storage/RegisteredBlobStorage.cs"] = "файл кладётся от имени «любого» (ТЗ CORE-37.2): маркер резервной копии для чтения, записать его — промах кода, а не действие человека",
        ["BHS.CRG.Infrastructure/Onec/OnecSourceResolver.cs"] =
            "проверка переноса получила разные публикации или идентификаторы источника: обе связи собирает сервер из одной конфигурации, расхождение означает ошибку вызывающего кода",
        ["BHS.CRG.Infrastructure/Onec/OnecRefreshLease.cs"] =
            "потеря владения сессией PostgreSQL прерывает работу исполнителя. Статус попытки восстанавливается под новым замком",
        ["BHS.CRG.Infrastructure/DataSets/StreamingSheetFonts.cs"] = "NPOI сменил устройство потокового листа, и замер ширины шрифтом машины выключить нечем: несовместимость пакета, которую ловят тесты выгрузки до выпуска, а не отказ человеку",
        ["BHS.CRG.Infrastructure/Generation/TypstGenerator.cs"] = "сбой компилятора Typst: stderr с путями временной папки — диагностика для лога",
        ["BHS.CRG.Application/Generation/ComputedFieldResolver.cs"] =
            "проба расчёта обязана восстановить прочитанные коллекции до повторного применения записи; расхождение означает дефект отката, диагностика остаётся в серверном журнале",
        ["BHS.CRG.Application/Documents/CommonDataRefs.cs"] = "назначение чтения не названо (issue #1185): промах кода, собравшего запрос, а не действие человека — адреса на неназванное отвечают своим 400 раньше",
        // TypstProcess.cs отсюда УБРАН (issue #1059): «Typst не запустился» перестало быть
        // framework-отказом. Прежнее решение — «нерабочая конфигурация, текст только в лог» —
        // держалось, пока этот отказ никуда, кроме ответа, не попадал. А попадал он дальше: места,
        // которые ловят сбой проверки синтаксиса, НЕ падают, а кладут ex.Message себе в поле
        // сообщения и показывают на экране — вместе с полным путём к программе на сервере. Теперь
        // это наш TypstUnavailableException: путь остаётся в журнале, человек получает «проверьте
        // установку Typst», а тот же текст спокойно проходит через Refusals.TextOr в тех местах.
        ["BHS.CRG.Infrastructure/Persistence/DomainObjectRepository.cs"] = "данные объекта изменены до чтения под блокировкой (issue #1232): промах кода-писателя, а не действие человека",
        ["BHS.CRG.Infrastructure/Generation/DocumentGeneratorFactory.cs"] = "формат вне перечисления — недостижимо снаружи",
        ["BHS.CRG.Infrastructure/Persistence/ModuleLostReferenceScan.cs"] = "сущности цели нет в модели ядра — дефект таблицы соответствия, ловит ModuleReferenceInventoryTests",
        ["BHS.CRG.Infrastructure/Jobs/JobBackgroundService.cs"] = "неизвестный вид фоновой задачи — дефект реестра задач",
        ["BHS.CRG.Infrastructure/Jobs/OperationLauncher.cs"] = "план фонового распознавания без допуска — дефект планирования задачи",
        ["BHS.CRG.Application/Recognition/RecognitionProfileCatalog.cs"] = "негодное объявление профилей распознавания — отказ при старте, дефект модуля",
        ["BHS.CRG.Infrastructure/Recognition/RecognitionKinds.cs"] = "вид профиля не описан в реестре — дефект",
        ["BHS.CRG.Infrastructure/Recognition/WholeFileRecognition.cs"] =
            "вид, который одним вызовом на файл не читается, попросили так прочитать — дефект вызывающего кода, человеку его не исправить",
        ["BHS.CRG.Infrastructure/Recognition/RecognitionProfileProvider.cs"] = "не сработал сидинг при старте — дефект развёртывания",
        ["BHS.CRG.Infrastructure/DataSets/DataSetParserFactory.cs"] = "нет парсера для формата — дефект реестра парсеров",
        ["BHS.CRG.Infrastructure/DataSets/DataSetBlobWrite.cs"] = "не удалось прочитать сохранённые ссылки на файлы — очистка отменяется, причина остаётся в журнале",
        ["BHS.CRG.Infrastructure/Generation/UserLibMaterializer.cs"] = "сработала защита от записи за пределы дерева — обязана быть громкой, а не тихим 409",
        ["BHS.CRG.Infrastructure/Generation/TypeBlocksMaterializer.cs"] = "та же защита для блоков типов: пути формирует сервер, выход за папку компиляции — дефект, не отказ пользователю",
        ["BHS.CRG.Infrastructure/Generation/TypstCompileDirectory.cs"] = "блоки типов не записались в папку компиляции — сбой файловой системы сервера, не отказ пользователю",
        ["BHS.CRG.Infrastructure/Backup/CoreFileScan.cs"] = "тип поля манифеста незнаком обходу файлов копии (issue #1422) — дефект модели, ловит CoreFileScanTests",
        ["BHS.CRG.Infrastructure/Storage/BlobStorage.cs"] = "путь берётся из базы, а не из запроса: «исправьте запрос» тут неверно по существу",
        ["BHS.CRG.Modules.Costs/Data/AllocationSplit.cs"] = "делить не на что или вес не больше нуля: цели и веса проверяет адрес предпросмотра раньше (AllocationMatrixEndpoints.Targets, DocumentTargetsAsync) и отказывает своими словами — сюда такое доходит только из нашего кода",
        ["BHS.CRG.Modules.Costs/Data/Invoice.cs"] = "номер записи книги проводок не растёт (E2, issue #1100): его ставит только InvoiceBook после своей сверки — человек до этого отказа не доходит",
        ["BHS.CRG.Modules.Costs/Data/InvoiceBook.cs"] = "строку счёта запирают вне транзакции: так вызвать запись в книгу может только наш код, связка записи всегда открывает транзакцию",
        ["BHS.CRG.Modules.Costs/Data/InvoiceBookPosting.cs"] = "проводка по книге: вид «открытие» или книга при другом допуске без прежних денег — промах вызывающего кода; книга, разошедшаяся с документом, — деньги менялись мимо книги. Человеку тут сказать нечего, а 500 с записью в лог честнее выравнивания, которое спрятало бы расхождение навсегда",
        ["BHS.CRG.Modules.Costs/Endpoints/InvoiceDesk.cs"] = "счёт правят вне запроса — версию, по которой собрана правка, назвать некому: так вызвать связку может только наш код (фоновая правка без своего пути), человек до этого отказа не доходит",
        ["BHS.CRG.Domain/Objects/DomainObject.cs"] = "документные свойства спросили у не-документа — дефект вызывающего кода",
        ["BHS.CRG.Domain/Notifications/Notification.cs"] = "уведомление адресовано и лично, и по праву разом — путаница в издателе; до пользователя такой отказ не доходит вовсе",
        ["BHS.CRG.Infrastructure/Activity/ActivityLog.cs"] = "сворачиваемый вид журнала пишут внутри транзакции со снимком (ТЗ CORE-28.2): замок цели не увидел бы записей, сделанных после снимка, и серия склеилась бы вслепую — промах вызывающего кода, человеку тут сказать нечего",
        ["BHS.CRG.Infrastructure/Persistence/AppDbContext.cs"] = "правка дописываемой записи (журнал действий, закрытие периода) — дефект кода, а не отказ пользователю: такой правки в интерфейсе нет вовсе (ТЗ CORE-28, CORE-35)",
        ["BHS.CRG.Infrastructure/Persistence/CatalogTypeReplacementLock.cs"] = "взятие транзакционной блокировки типа вне транзакции записи — ошибка внутреннего порядка вызовов; отказ удержать ссылку при восстановлении возвращается отдельно",
        ["BHS.CRG.Infrastructure/Persistence/DocumentTypeRepository.cs"] = "чтение схемы при аудите или переносе ключа вне транзакции блокировки карточек — ошибка внутреннего порядка вызовов; конфликт при параллельной записи схемы возвращается отдельно",
        ["BHS.CRG.Infrastructure/Persistence/WorkContentMaintenance.cs"] = "импорт вызвал обслуживание вне транзакции (Work-30): нарушен внутренний порядок сохранения копии",
        ["BHS.CRG.Application/Backup/BackupStorageOptions.cs"] = "негодная настройка каталога копий: отказ на старте, адресованный администратору в журнале, — до пользователя не доходит вовсе",
        ["BHS.CRG.Infrastructure/Backup/CountingStream.cs"] = "счётчик байтов: чтения и перемотки у него нет по устройству, до пользователя это не доходит",
        ["BHS.CRG.Infrastructure/Backup/BackupService.cs"] = "копию просят снять внутри чужой транзакции на уровне изоляции, где целостного снимка не бывает: так вызвать может только наш код, из интерфейса и из фоновой задачи копия снимается вне транзакции — отказ адресован тому, кто собирает код, и «исправьте запрос» тут неверно по существу (issue #1073, ревью PR #1108)",
        ["BHS.CRG.Infrastructure/Persistence/MigrationCensus.cs"] = "расхождение переписи справочника при миграции: приложение останавливается на старте (ТЗ CORE-31), отказ адресован администратору в журнале и до пользователя не доходит вовсе (issue #960)",
        ["BHS.CRG.Application/DataSets/ISystemDataProvider.cs"] = "системный набор объявлен не до конца: приложение не поднимается вовсе (StartupTasks, сторож SystemDataSetDeclarationTests), отказ адресован разработчику и администратору в журнале запуска и до пользователя не доходит (issue #965)",
        ["BHS.CRG.Application/Tables/TableColumns.cs"] = "вид колонки таблицы вне общего списка: виды задаёт код (перевод из объявления модуля в службе таблиц), а не запрос — это дефект перевода, и «исправьте запрос» тут неверно по существу (issue #1089)",
        ["BHS.CRG.Application/Schema/TagCatalog.cs"] = "два объявления одного кода тэга: реестр разрешается при СТАРТЕ (Program.cs, сторож TagCatalogTests.Реестр_разрешается_на_старте), поэтому приложение просто не поднимается, назвав оба объявления, и до пользователя отказ не доходит вовсе (issue #959)",
    };

    /// <summary>
    /// В Api доменных отказов не бросают вовсе: слой отвечает кодами, а не исключениями. Исключения
    /// здесь — только про сам процесс (не поднялся, не настроен), и они не про пользователя.
    /// </summary>
    private const string ApiOnly = "BHS.CRG.Api";

    [Fact]
    public void OurRefusals_AreThrownAsDomainExceptions()
    {
        var offenders = new List<string>();
        foreach (var project in Projects)
            foreach (var file in SourceTree.Files(project))
            {
                var rel = SourceTree.Relative(file);
                if (DeliberatelyFramework.ContainsKey(rel)) continue;
                var text = File.ReadAllText(file);
                foreach (Match m in FrameworkThrow.Matches(text))
                    offenders.Add($"{rel}:{SourceTree.LineOf(text, m.Index)}  throw new {m.Groups[1].Value}");
            }

        Assert.True(offenders.Count == 0,
            "Отказ брошен framework-типом — его текст пользователь не увидит, вместо него будет " +
            "«Внутренняя ошибка сервера»:\n" + string.Join("\n", offenders) + "\n\n" +
            "Если это отказ ПОЛЬЗОВАТЕЛЮ — возьмите InvalidRequestException / NotFoundException / " +
            "ConflictException / ForbiddenException. Если это внутренний инвариант — впишите файл в " +
            "DeliberatelyFramework с причиной.");
    }

    /// <summary>
    /// Имя в списке исключений, за которым больше нет ни одного такого throw, — след переезда.
    /// Оставленное, оно тихо разрешает следующему автору этого файла бросить что угодно.
    /// </summary>
    [Fact]
    public void ExemptionList_HasNoStaleEntries()
    {
        var stale = DeliberatelyFramework.Keys
            .Where(rel =>
            {
                var path = Path.Combine(SourceTree.SolutionDir, rel.Replace('/', Path.DirectorySeparatorChar));
                return !File.Exists(path) || !FrameworkThrow.IsMatch(File.ReadAllText(path));
            })
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();

        Assert.True(stale.Count == 0,
            "В списке исключений файлы, где framework-отказов больше нет: " + string.Join(", ", stale) +
            ".\nУберите строки — иначе список разрешает то, чего уже не делают.");
    }

    /// <summary>Слой API отвечает кодами; исключения здесь только про процесс, и их немного.</summary>
    [Fact]
    public void ApiLayer_DoesNotThrowDomainRefusals()
    {
        var domainThrow = new Regex(
            @"\bthrow\s+new\s+(InvalidRequestException|NotFoundException|ConflictException|ForbiddenException|UnprocessableRequestException)\b",
            RegexOptions.Singleline);

        var offenders = SourceTree.Files(ApiOnly)
            .Select(f => (file: f, text: File.ReadAllText(f)))
            .SelectMany(x => domainThrow.Matches(x.text).Select(m => $"{SourceTree.Relative(x.file)}:{SourceTree.LineOf(x.text, m.Index)}"))
            .ToList();

        Assert.True(offenders.Count == 0,
            "Доменный отказ брошен в слое API: " + string.Join(", ", offenders) + ".\n" +
            "Эндпоинт отвечает кодом (Results.BadRequest и соседи) — исключение здесь только " +
            "удлиняет путь до того же ответа.");
    }
}
