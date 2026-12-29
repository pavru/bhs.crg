# Правила src/server

ASP.NET Core 10 Minimal APIs, EF Core 10 с Npgsql, Mediator и PostgreSQL 18. Права на ASP.NET
Identity и JWT. Для документов качества предусмотрены Ollama, Anthropic и Gemini для распознавания,
Serper и Yandex для поиска. Jint вычисляет колонки DataSet на JavaScript.

## Состав solution

```text
BHS.CRG.slnx          — solution file (.NET 10 format)
BHS.CRG.Api/          — ASP.NET Core Minimal API (точка входа)
BHS.CRG.Application/  — Mediator команды/запросы, интерфейсы (IBlobStorage, IRepository)
BHS.CRG.Domain/       — доменные сущности (чистый C#, без зависимостей)
BHS.CRG.Infrastructure/ — EF Core, Garage (S3), Typst-генерация, распознавание/поиск, плагины
BHS.CRG.Plugins/      — контракты плагинов (IDataSourcePlugin)
BHS.CRG.Modules/      — КОНТРАКТЫ ядра для модулей: IAppModule, права, порты к данным, ModuleDbContext.
                        ⚠️ Ни одной ссылки на наши проекты — через него модуль получает ровно то,
                        что положено (ModuleBoundaryTests падает на любой ProjectReference)
BHS.CRG.Modules.Costs/ — модуль «Счета и накладные»: своя схема базы `costs`, свой набор миграций
                        (Migrations/), ссылки только на контракты и домен
BHS.CRG.Modules.Plan/ — модуль «Планирование» (этап 3): схема `plan`, устроен как `costs`.
                        Клиент — features/planning: «plan» в клиенте уже значит план документов (#796)
BHS.CRG.Modules.Work/ — модуль «Учёт работ» (этап 4): схема `work`, устроен как `costs` и `plan`.
                        ⚠️ `workNav` в клиенте — «рабочие пункты» меню, а не этот модуль
```

## Команды разработки

Запускай команды из корня репозитория. API при старте мигрирует сначала схему ядра, затем схемы
включённых модулей. Для тестов значков и кодировки компилятора нужен Typst CLI в PATH или `TYPST_PATH`.
Backend стоит за nginx. Адреса и проверка обратного прокси описаны в [deploy/AGENTS.md](../../deploy/AGENTS.md#стенды).

```bash
dotnet run --project src/server/BHS.CRG.Api
dotnet build src/server/BHS.CRG.slnx
dotnet test src/server/BHS.CRG.Tests/BHS.CRG.Tests.csproj
bash scripts/backend-tests.sh
dotnet test src/server/BHS.CRG.Tests/BHS.CRG.Tests.csproj --filter FileSizeRatchet
```

`backend-tests.sh` запускает набор с раскладкой CI: шесть процессов на отдельных базах, по два за раз.
Для одного класса используй `dotnet test --filter`. Описание сборки Release и лицензии ImageSharp —
в [deploy/AGENTS.md](../../deploy/AGENTS.md#поставка).

### Тестовые базы

Базы `dotnet test` удаляются общим завершением xUnit после остановки всех коллекций, в том числе
при падении теста. Оставшиеся соединения закрываются только по уникальной метке их прогона;
чужие подключения не обрываются. `BHS_TEST_KEEP_DB=1` сохраняет базы хостов для разбора. Имена выводите через
`TestDatabases`, хосты занимайте через `TestRunDatabase`: журнал содержит только точные имена баз
этого процесса, без паролей. Следующий завершившийся прогон убирает зарегистрированные остатки
оборванных процессов на том же сервере. Живой сосед, его подключения и явно сохранённые базы
не удаляются. Ошибка уборки даёт отказ прогона, журнал остаётся для повторной попытки.

Для разовых стендов вне тестового проекта также нужна уборка в `finally`/`trap`; не оставляйте
созданные вручную приёмочные базы после завершения проверки. Рабочая база `bhs_crg` неприкосновенна.

### Миграции EF

⚠️ **`--context` называем всегда**: контекстов несколько, и без него перепутанный `--project` молча
кладёт миграцию в чужой набор (почему — DEV_NOTES, «Второй контекст базы»).

| Схема | `--project` | `--context` | `--startup-project` |
|---|---|---|---|
| ядро | `src/server/BHS.CRG.Infrastructure` | `AppDbContext` | `src/server/BHS.CRG.Api` |
| `costs` | `src/server/BHS.CRG.Modules.Costs` | `CostsDbContext` | не нужен (фабрика контекста) |
| `plan` | `src/server/BHS.CRG.Modules.Plan` | `PlanDbContext` | не нужен |
| `work` | `src/server/BHS.CRG.Modules.Work` | `WorkDbContext` | не нужен |

```bash
dotnet ef migrations add <Name> --project src/server/BHS.CRG.Modules.Costs --context CostsDbContext

# Откат только что созданной миграции МОДУЛЯ — с --force: без него remove идёт в базу, а базы у
# фабрики нет, и команда падает, оставив файлы на месте.
dotnet ef migrations remove --force --project src/server/BHS.CRG.Modules.Costs --context CostsDbContext

# Ручное применение (обычно не нужно — app мигрирует сам). ⚠️ У МОДУЛЯ базу называет только
# окружение: без переменной — отказ адресом-заглушкой, нарочно.
ConnectionStrings__Postgres="Host=127.0.0.1;Port=5433;Username=postgres;Password=xxsystem;Database=bhs_crg" \
  dotnet ef database update --project src/server/BHS.CRG.Modules.Costs --context CostsDbContext
```

## Стенд 1С (OData)

**1С (OData)** — база `E:\Accounting\BHS.CRG`, `http://127.0.0.1:8090/bhs-crg/odata/standard.odata/`.
Копия рабочей (тесты могут писать), но данные настоящие: наружу не выпускаем. Работы с 1С — на
self-hosted раннере `runs-on: [self-hosted, 1c]`, и на PR **только своих**: пускает не `if:` workflow, а
хук на раннере `scripts/1c-stand/runner-job-started.ps1`. Новое событие или новый соавтор — сначала хук
и его тесты. Секреты — в окружении `1c`. Подробности —
[DEV_NOTES](../../docs/DEV_NOTES.md#стенд-1с-odata-и-раннер).

## REST API

Полный листинг — в [docs/DEV_NOTES.md](../../docs/DEV_NOTES.md#rest-api-основные-маршруты); источник
истины — `src/server/BHS.CRG.Api/Endpoints/`. Здесь — только то, на чём легко ошибиться:

- `schema`, `data` и `content` в телах запросов — **строка с JSON**, а не объект. Отправленный
  объект даёт отказ, по которому это не очевидно.
- **DOCX не поддерживается — на ВЫХОДЕ**: единственный формат генерации — `Pdf`. На ВХОДЕ Word и
  Excel читаются (issue #1270): файл счёта `.docx`, `.xlsx`, `.xls` прикладывается, показывается
  читаемым образом и распознаётся по нему. Фраза — не запрет принимать офисные файлы.
- Запись конфигурации закрыта **правом, а не ролью**: типы и поля — `core.types.edit`, Typst-шаблоны и
  библиотека — `id.config.edit`, настройки экземпляра — `core.system.manage`. Политики по имени роли
  (`Admin`) в API нет и заводить её нельзя (issue #989).
- Ход долгих операций доставляется **поллингом** (`GET /api/jobs/active`), не сокетом.
- Правки источника набора данных, собранные по его копии на странице, **обязаны назвать `ifMatch`**:
  обработка, извлечение (`PUT /api/datasets/sources/{id}`) и «Сохранить как шаблон» — `processingVersion`,
  материализация — `materializationVersion`. Без него — 400, с устаревшим — 409 «источник тем временем
  изменили» (issue #1141).
- **Пишущие адреса сущностей модулей и общих данных обязаны назвать версию заголовком `If-Match`** —
  значение приходит в ответе чтения полем `version`. Касается счетов (`/api/costs/invoices/{id}/…`),
  накладных (`/api/costs/waybills/{id}/…`), записей общих данных (`PUT /api/common-data/{id}`,
  `PUT /api/employees/{id}`), сохранённых представлений таблиц (`PUT` / `DELETE
  /api/tables/{адрес}/views/{id}`) и отчётов монтажника (`PUT` / `DELETE /api/work/reports/{id}`, `PUT
  /api/work/entry/reports/{id}`, подача `POST …/{id}/submit` у обоих, приёмка и возврат `POST
  /api/work/reports/{id}/accept` и `…/return`; правка ещё и с `changeId` — протокол повтора, DEV_NOTES). Без
  заголовка — 400, с устаревшим — 409. Названные исключения (уже поданный отчёт — 200 `alreadySubmitted` без сверки;
  решение не по статусу — 409 `report-status`, а не «изменили») и порядок отказов — в спецификациях `costs`, `core` и
  `work`.
- **Подсказки поля** (`GET /api/field-suggestions?type=&field=&q=&scope=&scopeId=&limit=`, issue #1530)
  различают ответы нарочно: поле, которое не подсказывается, — **200 и пусто**; неизвестный тип или
  поле — 400; таймаут (~300 мс) — **503, а не пусто**; нет прав ни на один источник — 403. `type` —
  любой тип семьи, где поле видно: объявившего сервер находит сам. Клиент зовёт адрес после ввода
  символа с задержкой, **не на фокус**: каждый вызов читает окно записей с данными.

Внутренняя кухня модуля `costs` (книга исправлений, взгляд «на момент закрытия», режимы НДС, удаление
черновиков), валюта учёта, назначение списков общих данных (`purpose`) и версия строки — в
[`openspec/specs/costs/spec.md`](../../openspec/specs/costs/spec.md) и
[`openspec/specs/core/spec.md`](../../openspec/specs/core/spec.md).

## Домен и генерация

### Права и режимы работы

1. **Настройка** (права `core.types.edit`, `id.config.edit`, `core.system.manage`,
   `core.users.manage`; в поставке — у роли «Администратор»): типы документов (схема полей),
   Typst-шаблоны, привязки наборов данных/плагинов, пользователи, настройки.
2. **Генерация** (права модуля `id`, `id.document.*`): комплект `DocumentSet`, реквизиты, связи с
   объектами, наборы данных и документы качества → PDF.

Роли — записи Identity в базе, у пользователя их несколько; права роли — коды
`модуль.объект.действие`, объявленные модулями (`AUTH-1`); действующие права — объединение прав всех
ролей. Разграничение в UI и API — по праву, а не по имени роли: адрес модуля закрыт воротами модуля и
права (`AUTH-8`, `AUTH-9`).

### Пайплайн генерации документа

```
DomainObject с документной фасетой (реквизиты JSON + $ref-ссылки на объекты)
    │
    ▼ EntityResolver — разворачивает $ref, сливает _baseRef-наследование, подмешивает объекты общих данных
    ▼ DataSetResolver / QualityLinkResolver — наборы данных и документы качества (по функциональным тэгам)
    ▼
GenerationContext (единый JSON-контекст)
    │
    ▼ TypstGenerator: контекст → data.json; шаблон + typeblocks.typ + userlib.typ → Typst CLI (TYPST_PATH)
    ▼
PDF
```

Шаблон — **Typst-документ** (`Template.Content`). При генерации во временной папке создаются
`data.json` (контекст), `typeblocks.typ` (авто-сгенерированные функции отображения составных типов),
`userlib.typ` (общая библиотека, правит админ); картинки из data-URI материализуются в файлы
(`TypstImageMaterializer`). Отладка — `GET /api/generate/debug-bundle/{instanceId}` (ZIP со всеми этими
файлами) во внешнем Typst.

### Модель данных ядра (PostgreSQL)

```
DocumentType: схема полей JSONB, Kind (Composite / Document), привязки плагинов
DomainObject: тип, Data JSONB (реквизиты + _baseRef), расположение (ScopeLevel, ScopeId),
              Facet — только у документов (документ живёт в (Set, setId)). Заменил прежние
              EntityCatalog / CommonDataEntry / DocumentInstance (issue #84)
Template: documentTypeId, Content TEXT (Typst); версии, одна действующая (TemplateCurrentVersion)
Construction → Section → DocumentSet (комплект)
GeneratedFile: objectId (документ), формат (только Pdf), путь в хранилище, шаблон
```

### Плагины

```csharp
interface IDataSourcePlugin
{
    string Id { get; }
    EntitySchema[] ProvidedSchemas { get; }
    Task<SearchResult> SearchAsync(string entityType, string query, CancellationToken ct);
    Task<JsonDocument> FetchAsync(string entityType, string externalId, CancellationToken ct);
}
```

.NET-плагины загружаются через `AssemblyLoadContext`. HTTP-плагины работают через стандартный REST-контракт (те же методы, но по HTTP).

### Типы документов, которым нужны шаблоны

АОСР, ЖурналПрокладкиКабеля, КабельныйЖурнал, ВедомостьМатериалов, ПротоколИзмеренияИзоляции, ПротоколИзмеренияЗаземления, ПротоколИзмеренияМеталосвязи, ПротоколИзмеренияФазаНоль, РеестрДокументов, РеестрРабот, ВедомостьСхем, ТитульныйЛист, ПНР-документы (5 форм).
