import { LOCALE_KEY, SYSTEM_LOCALE, resolveLocale } from '@/shared/hooks/useLocale';
import type { DatePrecision } from '@/shared/api/types';
import { dateMask, inMask } from './dateMask';

/**
 * Единственное место, где клиент превращает число, сумму и дату в текст для человека (задача N2
 * этапа 2, issue #1103; ТЗ COST-7.2, CORE-25.3).
 *
 * <p>До него настройка «Внешний вид» обещала формат, и ни один экран обещание не держал: тридцать
 * вызовов `toLocaleString('ru-RU')` по месту, три самодельных форматтера дат и четыре — чисел.
 * Сменив язык форматирования, человек видел новый формат в предпросмотре самой настройки — и
 * больше нигде. Прямой вызов `toLocale*`, `Intl.*Format` и `toFixed` вне этого каталога роняет
 * перепись (`format.census.test.ts`).</p>
 *
 * <p><b>Язык держит модуль, а не аргумент.</b> Половина потребителей — чистые функции без доступа к
 * контексту React («3 счёта на 412 500,00 ₽» собирается в `closing.ts`, подпись дубликата — в
 * `invoiceFields.ts`); протащить язык параметром значило бы дать каждому вызову возможность его
 * забыть — то есть вернуть то, от чего уходим. Значение сюда кладёт `LocaleProvider`, первый кадр
 * берёт его из зеркала в браузере — того же, каким пользуется сама настройка.</p>
 *
 * <p>⚠️ <b>Язык слушает ПОКАЗ, а не ввод.</b> Число в поле ввода (`formatInput`) пишется одинаково
 * при любом языке: его читают разбор формы и сервер, а они знают одну запись — см. там.</p>
 *
 * <p>⚠️ <b>Валюта учёта — настройка экземпляра</b> (issue #1248), одна на всех. Сюда её кладёт
 * `AppRoutes` из ответа о доступе, первый кадр берёт её из зеркала в браузере. Знак валюты нигде
 * больше не пишется: кому нужен он один, без суммы, — `currencySign()`.</p>
 */
export const DEFAULT_CURRENCY = 'RUB';
/** Зеркало валюты в браузере — чтобы первый кадр не рисовал рубль на экземпляре с тенге. */
export const CURRENCY_KEY = 'crg.currency';

let stored = readMirror();
// Известна ли валюта: из зеркала или от сервера. «Ещё не знаем» — не «рубль» (ревью PR #1306).
let known = false;
let currency = readCurrencyMirror();

function readMirror(): string {
  try { return localStorage.getItem(LOCALE_KEY) ?? SYSTEM_LOCALE; } catch { return SYSTEM_LOCALE; }
}

function readCurrencyMirror(): string {
  try {
    const mirrored = localStorage.getItem(CURRENCY_KEY);
    if (!mirrored || !isCurrency(mirrored)) return DEFAULT_CURRENCY;
    known = true;
    return mirrored;
  } catch { return DEFAULT_CURRENCY; }
}

/**
 * Годится ли код форматтеру. Спрашиваем у самого `Intl`, а не сверяем со списком: список валют
 * держит сервер, а уронить экран может только то, на чём бросает исключение конструктор.
 */
function isCurrency(code: string): boolean {
  try { new Intl.NumberFormat('ru-RU', { style: 'currency', currency: code }); return true; } catch { return false; }
}

/**
 * Сменить валюту учёта. Зовёт `AppRoutes` по ответу сервера; тестам — своя валюта на время проверки.
 *
 * <p>⚠️ Негодный код не принимается молча, и это не небрежность: сервер отдаёт только код из
 * закрытого списка, а строка не по форме роняла бы `Intl.NumberFormat` на каждом экране с суммой.
 * Остаться с прежней валютой здесь лучше, чем остаться без экрана.</p>
 */
export function setFormatCurrency(next: string): void {
  // Горячий путь первым (ревью PR #1306): зовут в каждом рендере корня маршрутов, а проверка
  // годности строит Intl-форматтер — на порядок дороже самого форматирования.
  if (known && next === currency) return;
  if (!isCurrency(next)) return;

  // Зеркало пишется и когда валюта совпала с умолчанием: иначе на рублёвом экземпляре оно не
  // появилось бы никогда, и страницы ждали бы ответа о доступе при каждой загрузке.
  known = true;
  try { localStorage.setItem(CURRENCY_KEY, next); } catch { /* зеркало — удобство, не хранилище */ }
  if (next === currency) return;
  currency = next;
  numbers.clear();
}

/**
 * Знает ли форматтер валюту экземпляра — из зеркала в браузере или из ответа сервера. Пока нет,
 * он рисует рубль наугад: в новом браузере на экземпляре с тенге первый кадр показал бы не ту
 * валюту. Спрашивает `ProtectedRoute` — и ждёт ответа о доступе, прежде чем рисовать страницы.
 */
export function currencyKnown(): boolean {
  return known;
}

/** Код валюты учёта, которой форматирует модуль. */
export function formatCurrency(): string {
  return currency;
}

/** Сменить язык форматирования. Зовёт `LocaleProvider`; тестам — свой язык на время проверки. */
export function setFormatLocale(next: string): void {
  if (next === stored) return;
  stored = next;
  numbers.clear();
  dates.clear();
}

/** Язык, которым форматирует модуль, — уже разрешённый («system» → язык браузера). */
export function formatLocale(): string {
  return resolveLocale(stored);
}

/**
 * Маска поля даты текстом на языке пользователя — для подписей и подсказок вне самого поля:
 * «ДД.ММ.ГГГГ», «MM/YYYY» (issue #1461). Поле подписано на настройку само и зовёт `dateMask`.
 */
export function dateMaskText(precision: DatePrecision = 'day'): string {
  return dateMask(formatLocale(), precision).text;
}

/**
 * Дата в записи маски поля на языке пользователя — там, где текст обязан совпасть с тем, как дату
 * набирают: «Дата не ранее 07/01/2026» под полем MM/DD/YYYY, сводка свёрнутого объекта рядом с его
 * полями (ревью PR #1544). Показ даты сам по себе — `formatDatePrecise`. Не ISO — как есть.
 */
export function formatDateInMask(iso: string, precision: DatePrecision = 'day'): string {
  return inMask(iso, formatLocale(), precision);
}

// Построение `Intl`-форматтера дороже самого форматирования на порядок, а таблица зовёт его на
// каждую ячейку — поэтому по одному на набор параметров. Параметры — константы модуля: собирать
// объект на каждый вызов ради форматтера, который уже лежит в кэше, значило бы платить за промах
// при каждом попадании.
const numbers = new Map<string, Intl.NumberFormat>();
const dates = new Map<string, Intl.DateTimeFormat>();

function numberFormat(key: string, options: Intl.NumberFormatOptions): Intl.NumberFormat {
  let format = numbers.get(key);
  if (!format) numbers.set(key, format = new Intl.NumberFormat(formatLocale(), options));
  return format;
}

function dateFormat(key: string, options: Intl.DateTimeFormatOptions): Intl.DateTimeFormat {
  let format = dates.get(key);
  if (!format) dates.set(key, format = new Intl.DateTimeFormat(formatLocale(), options));
  return format;
}

// ─── Числа ──────────────────────────────────────────────────────────────────────────────────────

// Не константа, в отличие от соседей: валюта — настройка. Объект собирается только при промахе
// кэша — `setFormatCurrency` его чистит.
const money = (): Intl.NumberFormatOptions =>
  ({ style: 'currency', currency, currencyDisplay: 'narrowSymbol' });
const AMOUNT: Intl.NumberFormatOptions = { minimumFractionDigits: 2, maximumFractionDigits: 2 };
const QUANTITY: Intl.NumberFormatOptions = { maximumFractionDigits: 3 };
const COUNT: Intl.NumberFormatOptions = { maximumFractionDigits: 0 };

/** Сумма со знаком валюты учёта: «412 500,00 ₽». Копейки пишутся всегда — «100 ₽» и «100,00 ₽» в
 * одной колонке читаются как разная точность. */
export function formatMoney(value: number): string {
  return (numbers.get('money') ?? numberFormat('money', money())).format(value);
}

/**
 * Знак валюты учёта без суммы: «₽», «₸», «Br» — для подписи единицы у поля ввода и для заголовка
 * колонки. Берётся у того же форматтера, что рисует суммы: вторая таблица знаков разошлась бы с
 * ним на первом же языке, где знак пишется иначе.
 */
export function currencySign(): string {
  const parts = (numbers.get('money') ?? numberFormat('money', money())).formatToParts(0);
  return parts.find(p => p.type === 'currency')?.value ?? currency;
}

/** Сумма без знака валюты — для колонки, у которой валюта названа в заголовке: «412 500,00». */
export function formatAmount(value: number): string {
  return numberFormat('amount', AMOUNT).format(value);
}

/**
 * Количество: «1 250», «7,25». Лишних нулей нет, знаков после запятой не больше трёх — столько
 * хранит база, и четвёртый был бы выдумкой округления.
 */
export function formatQuantity(value: number): string {
  return numberFormat('quantity', QUANTITY).format(value);
}

/** Количество с единицей: «40 м»; без единицы — одно число. Одно правило для матрицы, разноски и окон о строке. */
export function formatQuantityUnit(value: number, unit: string | null | undefined, maxFractionDigits?: number): string {
  const name = unit?.trim();
  const quantity = maxFractionDigits === undefined ? formatQuantity(value) : formatNumber(value, maxFractionDigits);
  return name ? `${quantity} ${name}` : quantity;
}

/**
 * Из чего язык складывает число — для разбора набранного (`parseNumber`): какой знак у него
 * десятичный и чем он делит разряды. Язык здесь называют явно: разбор читает чужой текст и вправе
 * спросить не о том языке, каким сейчас форматирует экран.
 */
export function numberParts(locale: string, sample: number): Intl.NumberFormatPart[] {
  return new Intl.NumberFormat(locale).formatToParts(sample);
}

/** Точный десятичный текст API: локаль меняет оформление, все цифры сохраняются. */
export function formatExactDecimal(value: string): string {
  const [whole, fraction] = value.split('.');
  const integer = BigInt(whole);
  const grouping = numberFormat('count', COUNT);
  const formatted = grouping.format(integer === 0n && whole.startsWith('-') ? -0 : integer);
  if (!fraction) return formatted;
  const separator = numberFormat('exact-separator', QUANTITY).formatToParts(1.1)
    .find(part => part.type === 'decimal')?.value ?? '.';
  const digits = numberFormat('exact-digit', { useGrouping: false, maximumFractionDigits: 0 });
  return formatted + separator + fraction.replace(/[0-9]/g, digit => digits.format(BigInt(digit)));
}
/** Счётчик — целое с разрядами: «12 480». */
export function formatCount(value: number): string {
  return numberFormat('count', COUNT).format(value);
}

/** Произвольное число с пределом знаков после запятой — для ячейки таблицы, чей смысл экран не знает. */
export function formatNumber(value: number, maxFractionDigits = 2): string {
  const key = `number:${maxFractionDigits}`;
  return (numbers.get(key) ?? numberFormat(key, { maximumFractionDigits: maxFractionDigits })).format(value);
}

/**
 * Знаков после запятой, при которых число в поле ввода равно сохранённому. Меньше нельзя: поле с
 * округлением при первом же сохранении записало бы округлённое вместо того, что лежало в базе.
 * Больше незачем: дальше начинается шум двоичной дроби (0,1 + 0,2).
 */
const EXACT = 10;

/**
 * Число для ПОЛЯ ВВОДА: «1250,5» — запятая, разрядов нет, цифры и минус обычные.
 *
 * <p>⚠️ <b>От языка не зависит, и это не недосмотр.</b> Текст поля читают разбор формы (`toNumber`) и
 * сервер, а они знают одну запись: десятичный знак — запятая или точка, разрядов нет. Напиши поле
 * число по-английски («1,250.5») или по-шведски (минус знаком U+2212) — и форма, открытая и
 * сохранённая без единой правки, записала бы 1,25 или не записала бы ничего (ревью PR #1207).
 * Языку ввод начнёт следовать вместе со строгим разбором набранного — это отдельная задача.</p>
 *
 * <p>Предел знаков называют только там, где поле показывает РАСЧЁТНОЕ число (остаток разнесения).
 * Значение из базы идёт без предела — см. `EXACT`.</p>
 */
export function formatInput(value: number | null | undefined, maxFractionDigits = EXACT): string {
  if (value == null || !Number.isFinite(value)) return '';
  return trimZeros(fixed(value, maxFractionDigits)).replace('.', ',');
}

/** Сумма для поля ввода: копейки всегда, разрядов нет — «1250,50». От языка не зависит, как и `formatInput`. */
export function formatInputAmount(value: number | null | undefined): string {
  if (value == null || !Number.isFinite(value)) return '';
  return fixed(value, 2).replace('.', ',');
}

/** Запись с точкой и заданным числом знаков; «-0» не пишется — такого числа человек не набирал. */
function fixed(value: number, digits: number): string {
  const text = value.toFixed(digits);
  return /^-0(\.0*)?$/.test(text) ? text.slice(1) : text;
}

function trimZeros(text: string): string {
  return text.includes('.') ? text.replace(/0+$/, '').replace(/\.$/, '') : text;
}

/** Размер файла: «512 Б», «1,5 МБ». */
export function formatBytes(bytes: number): string {
  if (bytes < 1024) return `${formatCount(bytes)} Б`;
  if (bytes < 1024 * 1024) return `${formatNumber(bytes / 1024, 1)} КБ`;
  // Гигабайты появились с issue #711: вложения столько не весят, а вот резервная копия с
  // библиотекой сканов — вполне, и «1433,6 МБ» читается заметно хуже, чем «1,4 ГБ».
  if (bytes < 1024 * 1024 * 1024) return `${formatNumber(bytes / 1024 / 1024, 1)} МБ`;
  return `${formatNumber(bytes / 1024 / 1024 / 1024, 1)} ГБ`;
}

// ─── Даты ───────────────────────────────────────────────────────────────────────────────────────

type DateLike = Date | string | number;

const DAY: Intl.DateTimeFormatOptions = { day: '2-digit', month: '2-digit', year: 'numeric' };
const DAY_UTC: Intl.DateTimeFormatOptions = { ...DAY, timeZone: 'UTC' };
const MONTH_UTC: Intl.DateTimeFormatOptions = { month: '2-digit', year: 'numeric', timeZone: 'UTC' };
const DAY_MONTH_UTC: Intl.DateTimeFormatOptions = { day: '2-digit', month: '2-digit', timeZone: 'UTC' };
const MINUTE: Intl.DateTimeFormatOptions = { ...DAY, hour: '2-digit', minute: '2-digit' };
const DAY_TIME: Intl.DateTimeFormatOptions = { day: '2-digit', month: '2-digit', hour: '2-digit', minute: '2-digit' };
const TIME: Intl.DateTimeFormatOptions = { hour: '2-digit', minute: '2-digit' };
const TIME_SECONDS: Intl.DateTimeFormatOptions = { ...TIME, second: '2-digit' };

const DATE_ONLY = /^(\d{4})-(\d{2})-(\d{2})$/;
/** Момент в записи ISO: день, «T» и время. Всё прочее строкой — не дата, а чей-то текст. */
const ISO_MOMENT = /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}/;

/**
 * Календарный день из `ГГГГ-ММ-ДД` — полночью по Гринвичу, чтобы форматировать в том же поясе.
 * `null` — такого дня нет («2026-13-45»): `Date.UTC` молча перекатил бы его в другой месяц.
 */
function calendarDay(text: string): Date | null {
  const m = DATE_ONLY.exec(text);
  if (!m) return null;
  const date = new Date(Date.UTC(+m[1], +m[2] - 1, +m[3]));
  return date.getUTCFullYear() === +m[1] && date.getUTCMonth() === +m[2] - 1 && date.getUTCDate() === +m[3]
    ? date : null;
}

/**
 * Дата без времени: «05.10.2026».
 *
 * <p>⚠️ Строка вида `2026-10-05` — календарный день, а не момент: `new Date('2026-10-05')` читает её
 * как полночь по Гринвичу, и западнее Гринвича день становится вчерашним. Поэтому такая строка
 * форматируется в том же поясе, в каком разобрана. Момент со временем — в поясе браузера.</p>
 *
 * <p>⚠️ Строка, которая не запись ISO, возвращается КАК ЕСТЬ и в `new Date` не попадает: «05.10.2026»
 * из нераспознанного реквизита браузер прочёл бы как десятое мая и показал бы уверенно — день и
 * месяц переставлены, отказа нет (ревью PR #1207).</p>
 */
export function formatDate(value: DateLike): string {
  if (typeof value !== 'string') return render(value, 'day', DAY);
  if (DATE_ONLY.test(value)) {
    const day = calendarDay(value);
    return day ? dateFormat('day:utc', DAY_UTC).format(day) : value;
  }
  return ISO_MOMENT.test(value) ? render(value, 'day', DAY) : value;
}

/**
 * Календарный день из значения, у которого время — не смысл, а способ хранения: колонка вида «дата»
 * отдаёт и `2026-10-05`, и `2026-10-05T00:00:00Z`. День берётся из записи, пояс браузера его не
 * двигает. Неполное («2026», «2026-07») и нечитаемое — как есть.
 */
export function formatDay(value: string): string {
  const day = calendarDay(value.slice(0, 10));
  return day ? dateFormat('day:utc', DAY_UTC).format(day) : value;
}

/**
 * День и месяц календарного дня без года: «02.11» — шкала недель ленты, где год сказан над ней. Неполное и
 * нечитаемое — как есть.
 */
export function formatDayMonth(value: string): string {
  const day = calendarDay(value.slice(0, 10));
  return day ? dateFormat('daymonth:utc', DAY_MONTH_UTC).format(day) : value;
}

/**
 * Дата с точностью типа поля (issue #60): год — «2026», месяц — «07.2026», день — «01.07.2026».
 * Хранится всегда полный день; здесь скрываются дополненные части. Нечитаемое — как есть.
 */
export function formatDatePrecise(iso: string | null | undefined, precision: DatePrecision = 'day'): string {
  if (!iso) return '';
  const day = calendarDay(iso.slice(0, 10));
  if (!day) return iso;
  if (precision === 'year') return iso.slice(0, 4);
  return precision === 'month'
    ? dateFormat('month:utc', MONTH_UTC).format(day)
    : dateFormat('day:utc', DAY_UTC).format(day);
}

/** Дата и время до минут: «05.10.2026, 14:32». */
export function formatDateTime(value: DateLike): string {
  return render(value, 'minute', MINUTE);
}

export function formatDateTimeSeconds(value: DateLike): string {
  return render(value, 'second', { ...MINUTE, second: '2-digit' });
}

/** День и время без года — для ленты недавнего: «05.10, 14:32». */
export function formatDayTime(value: DateLike, timeZone?: string): string {
  return timeZone ? render(value, `daytime:${timeZone}`, { ...DAY_TIME, timeZone }) : render(value, 'daytime', DAY_TIME);
}

/**
 * Когда — для ленты недавнего: «только что», «12 мин назад», «3 ч назад», дальше суток — день и время
 * (`formatDayTime`). Уведомления и «Недавние» Главной говорят одним языком.
 */
export function formatAgo(value: string, now = Date.now()): string {
  const s = (now - new Date(value).getTime()) / 1000;
  if (s < 60) return 'только что';
  if (s < 3600) return `${Math.floor(s / 60)} мин назад`;
  if (s < 86400) return `${Math.floor(s / 3600)} ч назад`;
  return formatDayTime(value);
}

/** Время до минут: «14:32». */
export function formatTime(value: DateLike): string {
  return render(value, 'time', TIME);
}

/**
 * Тот же ли это день, что сегодня, — по часам браузера. Одно правило на «сегодня в 14:32» и «Сохранено · 14:32»
 * (ревью PR #1837): переедет на пояс компании — переедет везде.
 */
export function isToday(value: DateLike): boolean {
  const date = value instanceof Date ? value : new Date(value);
  return date.toDateString() === new Date().toDateString();
}

/** Время до секунд: «14:32:07». */
export function formatTimeSeconds(value: DateLike): string {
  return render(value, 'time:second', TIME_SECONDS);
}

function render(value: DateLike, key: string, options: Intl.DateTimeFormatOptions): string {
  const date = value instanceof Date ? value : new Date(value);
  return Number.isNaN(date.getTime()) ? String(value) : dateFormat(key, options).format(date);
}
