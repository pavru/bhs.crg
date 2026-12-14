import { WORK_REVIEW_REPORT_PERMISSIONS } from '@/shared/api/work';
import { CALENDAR_READ } from '@/shared/api/planningCalendars';
import { ONEC_NOMENCLATURE_READ } from '@/shared/api/onecNomenclature';
import { Apartment, Assignment, Balance, BarChart, Bookmark, BugReport, Build, Calculate, CalendarCheck, Database, Description, DocumentScanner, Engineering, Group, HistoryIcon, Home, Label, Layers, LinkIcon, LocalShipping, MenuBook, Person, Print, ReceiptLong, Settings, Table, TableChart, VerifiedUser, type FilledIconDef, type IconDef } from './icons';

/**
 * Пункты навигации — общий источник для сайдбара (AppShell) и командной палитры (Ctrl+K).
 *
 * Каждый пункт называет, чем он открывается (ТЗ AUTH-16): правом, модулем или и тем и другим.
 * Названий ролей здесь нет и быть не может — навигация строится только по ответу
 * `/api/account/access` (AUTH-14).
 *
 * ⚠️ Право у пункта — то же, что стоит на ГРУППЕ АДРЕСОВ, которую открывает экран. Разойдясь,
 * они дают худший из ответов: пункт виден, а всё внутри отвечает отказом. Проверяется это не
 * глазами — тест сверяет состав пунктов с тем, что отдаёт живое приложение.
 */
export interface NavItem {
  to: string;
  label: string;
  icon: IconDef;
  /**
   * Право, без которого пункт не показывается. Список — «любое из» (plan-02): пункт виден при любом
   * праве списка, а его адреса стоят под `AppPolicies.AnyPermission` с тем же списком.
   */
  permission?: string | string[];
  /** Право, обязательное вместе с условием permission. */
  requiredPermission?: string;
  /** Модуль, без доступа к которому пункт не показывается. */
  module?: string;
  /**
   * Раздел ЯДРА, которому принадлежит пункт (issue #1001): рабочее пространство показывает его, если
   * раздел объявил хоть один модуль пространства (`CoreSections` на сервере, те же коды). Пункт
   * модуля раздела не называет — он входит в пространство своим модулем.
   */
  section?: string;
  /** Раздел рейла, в подпанели которого стоит пункт (issue #1429). */
  rail: RailId;
  /**
   * Группа подпанели. Пункты одной группы стоят подряд; пункт без группы — в начале подпанели, над
   * группами. Порядок пунктов в массиве и есть порядок в подпанели.
   */
  group?: string;
  /**
   * Ранг страницы входа (plan-02, ТЗ AUTH-16.1): после входа открывается видимый пункт с наименьшим
   * рангом — см. `entryPage.ts`. Пункту ядра ранг ниже Главной (`HOME_ENTRY_RANK`) запрещён.
   */
  entry?: number;
}

/**
 * Разделы рейла (issue #1429): рейл называет РАЗДЕЛ, а страницы раздела — в его подпанели. Так рейл
 * короток на любом экране, а двадцать пунктов перестают быть одним списком, который надо прочесть
 * целиком, чтобы найти нужное.
 */
export type RailId = 'home' | 'constructions' | 'data' | 'costs' | 'plan' | 'work' | 'system';

export interface RailSectionDef {
  id: RailId;
  /** Подпись в рейле: под значком 80 px, поэтому одно короткое слово. */
  label: string;
  /** Значок с вариантом заливки: выбранный раздел в рейле и нижней навигации залит ([UI-60]). */
  icon: FilledIconDef;
  /** Заголовок подпанели — полное имя раздела. */
  title: string;
  /** Строка под заголовком: что в разделе, чтобы не открывать его наугад. */
  hint: string;
  /**
   * Где у раздела подпанель. Поля нет — на каждой его странице. `{ onlyAt }` — только на странице
   * списка раздела, а не в карточке под ним: карточка стройки ведёт свою навигацию (`ListDetailShell`),
   * и две панели навигации рядом оставили бы содержимому 650 px из 1440 (эпик #1428). `false` —
   * подпанели нет нигде: у Главной одна страница, и подпанель повторяла бы рейл (shell-08).
   */
  panel?: false | { onlyAt: string };
  /**
   * Раздел администрирования: в рейле — под чертой, без строки «вне пространства», на телефоне — не в
   * нижней строке, а пунктом «Администрирование» меню профиля. Пространством его пункты не сужаются:
   * прятать «Пользователей» за пространством «Счета» значило бы заставлять администратора
   * переключаться ради своего же меню (ТЗ AUTH-16.1). Раньше признак звался `unscoped`, и Главная
   * (пространством тоже не сужается) с ним стала бы «Администрированием» (shell-08): не сужает пункт
   * без модуля и раздела (`inWorkspace`), а не признак раздела.
   */
  admin?: boolean;
}

export const railSections: RailSectionDef[] = [
  // Главная («Продолжить работу», shell-08, [UI-33]) — первой: одна страница, подпанели нет.
  { id: 'home', label: 'Главная', icon: Home, title: 'Главная',
    hint: 'Что ждёт вас и что вы открывали недавно', panel: false },
  { id: 'constructions', label: 'Стройки', icon: Apartment, title: 'Стройки',
    hint: 'Объекты, разделы и комплекты документов', panel: { onlyAt: '/document-sets' } },
  { id: 'data',   label: 'Данные', icon: Database,   title: 'Данные',
    hint: 'Справочники, наборы данных и сверка' },
  // Подпись «Затраты» (было «Учёт»), заголовок прежний — решение макета П0 (plan-02, 22.10.2026).
  { id: 'costs',  label: 'Затраты', icon: Calculate, title: 'Учёт затрат',
    hint: 'Счета, накладные, закрытие месяца' },
  // Модуль «Планирование» (plan-02, макет П0) — последним рабочим разделом: ни у кого привычное не
  // сдвигается. Подпись «Планы»: «Планирование» в 80 px не помещается, «Сметы» сужает раздел, а «План»
  // занят модулем ИД (% плана у разделов). Пока у раздела нет видимых пунктов, его нет в рейле.
  { id: 'plan',   label: 'Планы',  icon: Assignment, title: 'Планирование',
    hint: 'Сметы, коммерческие предложения, прайс-лист и календарь' },
  // Модуль «Учёт работ» (work-03, макет Р0, выбор владельца 11.11.2026) — за «Планами». Подпись «Работы»
  // совпадает с блоком «Работы» карточки стройки — владелец это принял; «Учёт работ» в 80 px не
  // помещается. Значок — «человек в каске»: гаечный ключ занят «Системой», планшет — «Планами».
  // `workNav` ниже — «рабочие пункты» против `settingsNav`. Без открытых пунктов модуля раздела в рейле нет.
  { id: 'work',   label: 'Работы', icon: Engineering, title: 'Учёт работ',
    hint: 'Отчёты о работах, приёмка, сводка и назначения' },
  // Подпись «Система», заголовок «Администрирование»: полное слово в 80 px рейла не помещается
  // (решение владельца, 17.10.2026).
  { id: 'system', label: 'Система', icon: Build,    title: 'Администрирование',
    hint: 'Типы, шаблоны, пользователи и параметры', admin: true },
];

/**
 * Ранг Главной («Продолжить работу», `shell-08-home`, решение владельца 22.10.2026, вариант Б).
 * Одна шкала для всех модулей: пункт модуля открывается вместо Главной, только если его ранг меньше
 * (`entryPage.ts`). Лежит здесь, а не в `entryPage.ts`: тот читает этот файл, и константа там
 * была бы циклом импорта, на котором пункт Главной ниже встречал бы её ещё не объявленной.
 */
export const HOME_ENTRY_RANK = 100;

/**
 * Ранги страницы входа пунктов модуля «Учёт работ» (work-03, ТЗ AUTH-16.1, WORK-2; макет Р0, выбор
 * владельца 11.11.2026). Пункты заводят change экранов и берут ранг отсюда, а не пишут число по месту:
 * порядок рангов — решение макета, и два числа в двух файлах разошлись бы молча.
 *
 * - `myReports` — «Мои отчёты» (`work.report.own`, work-22): монтажник после входа попадает на свои
 *   отчёты, а не на Главную (WORK-2).
 * - `review` — «Приёмка» (work-21): аккаунт с одним модулем «Учёт работ» без своих отчётов входит в
 *   приёмку; со своими отчётами и приёмкой — в «Мои отчёты», поэтому ранг больше.
 *
 * Оба меньше Главной, но действуют лишь при одном модуле аккаунта (правило `entryPage.ts`, plan-02):
 * «Менеджер проекта» и «Администратор» входят на Главную. «Сводке» (work-23) и «Назначениям» (work-12)
 * ранга нет: Р0 не делает их страницей входа, и аккаунт, которому видны только они, входит на Главную.
 *
 * Порядок пунктов в подпанели «Работ» — «Мои отчёты», «Приёмка», «Сводка», «Назначения»: от личного к
 * общему, как жизнь отчёта (Р0). «Вариантов работ» в разделе нет — они правятся в «Общих данных»: пункт
 * здесь открыл бы раздел ролям без модуля.
 */
export const WORK_ENTRY_RANK = { myReports: 10, review: 20 } as const;

const COSTS_REPORTS = 'Отчёты и закрытие месяца';
const PLAN_DIRECTORIES = 'Справочники';

export const workNav: NavItem[] = [
  // Главная ([UI-33], shell-08): без права и модуля — открыта каждому вошедшему и входит в любое
  // пространство (`inWorkspace`). Адрес — `/home`: `/` — расчёт страницы входа (В-4).
  { to: '/home',            label: 'Главная',             icon: Home,       rail: 'home', entry: HOME_ENTRY_RANK },
  { to: '/document-sets',   label: 'Стройки',            icon: Apartment,  permission: 'core.constructions.read', section: 'constructions', rail: 'constructions' },
  { to: '/common-data',     label: 'Общие данные',        icon: Database,    permission: 'core.catalog.read', section: 'catalog', rail: 'data' },
  { to: '/common-data/onec-nomenclature', label: 'Сопоставление с 1С', icon: LinkIcon,
    permission: ONEC_NOMENCLATURE_READ, requiredPermission: 'core.catalog.read', section: 'catalog', rail: 'data' },
  // Справочник сотрудников и связь с учётными записями (ТЗ WORK-27, WORK-47; work-01) — после «Общих данных»,
  // без группы (B15). Закрыт своим правом чтения: право на общие данные его не открывает, и наоборот.
  { to: '/employees',       label: 'Сотрудники',          icon: Person,      permission: 'core.employees.read', section: 'employees', rail: 'data' },
  { to: '/datasets',        label: 'Наборы данных',       icon: Layers,      permission: 'core.datasets.read', section: 'datasets', rail: 'data' },
  { to: '/quality-docs',    label: 'Документы качества',  icon: VerifiedUser, module: 'id', rail: 'data' },
  // Право И модуль: доступ к модулю и право заводить счета — разные вещи (у бухгалтера есть первое
  // без второго), а пункт обязан закрываться тем же правом, что стоит на группе адресов экрана.
  { to: '/invoices',        label: 'Счета',               icon: ReceiptLong, module: 'costs',
    permission: 'costs.invoice.read', rail: 'costs' },
  { to: '/purchase-requests', label: 'Заявки',           icon: Assignment, module: 'costs',
    permission: 'costs.request.read', rail: 'costs' },
  // Накладные закрыты СВОИМ правом (ТЗ COST-29): право на счета их не открывает, и наоборот.
  { to: '/waybills',        label: 'Накладные',           icon: LocalShipping, module: 'costs',
    permission: 'costs.waybill.read', rail: 'costs' },
  // «Реестр счетов» — готовое представление таблицы счетов (ТЗ COST-20.1, задача G4). Закрыт МОДУЛЕМ,
  // без права: ключ таблицы — код модуля, и открывается она всякому, кому открыт «Счета и накладные».
  // Суммы в ней закрывает право на счета — причиной у колонки, а не отказом экрана.
  { to: '/tables/costs.invoices/registry', label: 'Реестр счетов', icon: Table, module: 'costs',
    rail: 'costs', group: COSTS_REPORTS },
  // «Затраты по стройке» (ТЗ COST-20, задача G5): суммы по всем стройкам экземпляра — своим правом на
  // отчёты, а не правом на счета. Оно включает чтение счетов, так что ссылки отчёта в реестр открыты.
  { to: '/site-costs',      label: 'Затраты по стройке',  icon: BarChart, module: 'costs',
    permission: 'costs.report.read', rail: 'costs', group: COSTS_REPORTS },
  // Закрытие периода — служба ядра (ТЗ CORE-35): пункт не зависит от модулей. Право то же, что на
  // адресах закрытия и отмены; сами границы читает любой вошедший, но экран существует ради действия.
  { to: '/periods',         label: 'Учётный период',      icon: CalendarCheck, permission: 'core.period.close',
    section: 'periods', rail: 'costs', group: COSTS_REPORTS },
  { to: '/reconciliations', label: 'Сверка',              icon: Balance,       permission: 'core.reconciliation.run',
    section: 'reconciliations', rail: 'data' },
  // Сметы всех строек (plan-09, ТЗ PLAN-20) — первый пункт раздела «Планы»: с ним раздел появляется в рейле.
  // Право И модуль, как у «Счетов»: адреса смет закрыты `plan.estimate.read` под воротами модуля.
  { to: '/estimates',       label: 'Сметы',               icon: TableChart, module: 'plan',
    permission: 'plan.estimate.read', rail: 'plan' },
  { to: '/offers',          label: 'Коммерческие предложения', icon: Description, module: 'plan',
    permission: 'plan.offer.read', rail: 'plan' },
  { to: '/price-list',      label: 'Прайс-лист',          icon: ReceiptLong, module: 'plan',
    permission: 'plan.offer.read', rail: 'plan' },
  { to: '/production-calendar', label: 'Производственный календарь', icon: CalendarCheck, module: 'plan',
    permission: [...CALENDAR_READ], rail: 'plan' },
  // Запомненные сопоставления смет (plan-09, ответ П1): справочник модуля — им исправляют неверно запомненное.
  { to: '/rate-matches',    label: 'Запомненные сопоставления', icon: Bookmark, module: 'plan',
    permission: 'plan.estimate.read', rail: 'plan', group: PLAN_DIRECTORIES },
  { to: '/my-reports',    label: 'Мои отчёты', icon: Assignment, module: 'work',
    permission: 'work.report.own', rail: 'work', entry: WORK_ENTRY_RANK.myReports },
  { to: '/my-assignments', label: 'Мои задания', icon: Assignment, module: 'work',
    permission: 'work.report.own', rail: 'work' },
  { to: '/work-review',     label: 'Приёмка', icon: Assignment, module: 'work',
    permission: [...WORK_REVIEW_REPORT_PERMISSIONS, 'work.unlisted.read', 'work.crew.approve', 'work.nonproject.review'], rail: 'work', entry: WORK_ENTRY_RANK.review },
  { to: '/work-summary',    label: 'Сводка', icon: TableChart, module: 'work',
    permission: [...WORK_REVIEW_REPORT_PERMISSIONS, 'work.nonproject.review'], rail: 'work' },
  { to: '/work-daily-assignments', label: 'Дневные задания', icon: Assignment, module: 'work',
    permission: ['work.assignment.edit', 'work.dailyassignment.all', 'work.nonproject.assign'], rail: 'work' },
];

/**
 * Страницы под адресом «Строек», принадлежащие ДРУГОМУ модулю или разделу (issue #1001, ревью PR
 * #1330): комплект лежит под `/document-sets`, но это модуль ИД. По одному префиксу пункта меню он
 * считался бы «Стройками» и в пространстве без ИД открывался бы без плашки «вне пространства».
 *
 * Панели карточки стройки сюда не вписываются: их записи следуют из реестра панелей
 * (`constructionPanels.ts`, plan-02), полный список — `allPageOwners` там же.
 *
 * ⚠️ Список повторяет маршруты `DocumentSetsPage`. Разойтись им не даёт тест
 * (`workspaceRoutes.test.ts`): каждый маршрут комплекта обязан найтись здесь, а маршрут стройки и
 * раздела — нет.
 */
export interface PageOwner {
  match: RegExp;
  label: string;
  module?: string;
  section?: string;
}

export const pageOwners: PageOwner[] = [
  { match: /^\/document-sets\/[^/]+\/sets\/[^/]+/, label: 'Комплект документов', module: 'id' },
];

const DOCS = 'Документы';
const PEOPLE = 'Люди и доступ';
const WATCH = 'Наблюдение';
const GENERAL = 'Общее';

export const settingsNav: NavItem[] = [
  { to: '/document-types',       label: 'Типы документов',       icon: MenuBook, permission: 'core.types.read', rail: 'system', group: DOCS },
  { to: '/templates',            label: 'Шаблоны',               icon: Description, permission: ['id.config.edit', 'core.print.edit'], rail: 'system', group: DOCS },
  { to: '/composite-types',      label: 'Составные типы',        icon: Layers,   permission: 'core.types.read', rail: 'system', group: DOCS },
  { to: '/field-types',          label: 'Типы полей',            icon: Label,      permission: 'core.types.read', rail: 'system', group: DOCS },
  // «Сопоставление полей» (issue #1101) — рядом с типами и тем же правом: экран пишет схему типа
  // (тэг типа, тэг поля) адресом редактора. Право на настройку системы его не открывает.
  { to: '/field-mapping',        label: 'Сопоставление полей',   icon: LinkIcon,    permission: 'core.types.read', rail: 'system', group: DOCS },
  { to: '/recognition-profiles', label: 'Профили распознавания', icon: DocumentScanner, permission: 'core.recognition.settings', rail: 'system', group: DOCS },
  { to: '/print-profiles',       label: 'Профили печати',        icon: Print,  permission: 'core.system.manage', rail: 'system', group: DOCS },
  { to: '/users',                label: 'Пользователи',          icon: Group,    permission: 'core.users.manage', rail: 'system', group: PEOPLE },
  { to: '/roles',                label: 'Роли и права',          icon: VerifiedUser, permission: 'core.users.manage', rail: 'system', group: PEOPLE },
  { to: '/activity',             label: 'Журнал действий',       icon: HistoryIcon,  permission: 'core.audit.read', rail: 'system', group: WATCH },
  { to: '/bug-reports',          label: 'Сообщения об ошибках',  icon: BugReport,      permission: 'core.support.review', rail: 'system', group: WATCH },
  // «Параметры системы», а не «Настройки» (issue #1429): рядом с «Администрированием» слово
  // «настройки» читалось бы как «всё, что здесь», а это один экран.
  { to: '/settings',             label: 'Параметры системы',     icon: Settings, permission: 'core.system.manage', rail: 'system', group: GENERAL },
];
