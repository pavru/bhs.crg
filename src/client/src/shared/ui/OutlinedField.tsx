import { useState, type CSSProperties, type FocusEvent, type ReactNode } from 'react';
import { ICON_BUTTON_XS } from './buttonClasses';
import { Icon } from './Icon';
import { DocumentScanner, ErrorIcon } from './icons';
import { cellLine, fieldLabelRest, FieldMarkContext, MARK_SPACE, SCAN_NOTE, type FieldDensity } from './fieldBox';
import { isLayerFocus } from './layerFocus';
import { Tooltip } from './Tooltip';

// Ширина метки в покое (`raise="auto"`) — до текста, её даёт `fieldLabelRest` той же таблицей, что и отступ
// текста. Всплывшая — до рамки. Строкой целиком: Tailwind собирает классы по тексту файла.
const RAISED_WIDTH = 'peer-focus:max-w-[calc(100%-1.5rem)] peer-[:not(:placeholder-shown)]:max-w-[calc(100%-1.5rem)]';

/**
 * Оболочка MD3 outlined-поля (issue #565): рамка с НАСТОЯЩИМ вырезом под меткой (fieldset+legend),
 * сама метка, состояния фокуса/ошибки и подпись под полем. Контрол внутрь передаётся детьми.
 *
 * Появилась, потому что разметка выреза уже была продублирована в `TextField` (#178) и `DateField`
 * (#176), а пикер типа и `Select` дали бы третью и четвёртую копию. Контейнер прозрачный, поэтому
 * поле корректно выглядит на ЛЮБОМ фоне (surface/base/карточка), а не только на surface;
 * тема light/dark — через токены.
 *
 * Метка живёт в двух режимах, и это не украшение, а разные механики:
 *
 * - `raise="auto"` — метка всплывает по CSS: покоится по центру у пустого поля и уезжает в вырез
 *   при фокусе или заполнении. Работает только если ребёнок — сам `<input>` с классом `peer` и
 *   `placeholder=" "` (по `:placeholder-shown` CSS и отличает пустое поле). Так живёт `TextField`.
 * - `raise="always"` — метка ПОСТОЯННО во всплывшем положении, вырез всегда открыт. Нужен там, где
 *   у контрола нет состояния «пусто» в смысле CSS: у даты всегда видны плейсхолдеры сегментов
 *   (штатный MD3-паттерн для полей с форматной подсказкой), у кнопки-триггера пикера — значок и
 *   имя выбранного. Фокус в этом режиме приходит пропом `focused`: он живёт на составном контроле,
 *   а не на единственном input, и поймать его селектором нельзя.
 *
 * Размеров три ([UI-69], sharedui-md3-11): `density="form"` — поле формы 56 с подписью в вырезе, `dense` —
 * плотное поле 40 без выреза: строка настроек, шапка колонки с вводом. Имя плотного поля — та же подпись,
 * только для диктора (`sr-only`): видимое имя ему дают шапка колонки или строка. `cell` ([UI-78],
 * sharedui-md3-14) — поле в клетке сетки правки: как плотное, но без рамки — черта только у фокуса и ошибки
 * (`cellLine`), а подписи нет и для диктора — имя клетке даёт `aria-label` самого контрола. Высоту, отступы и роль текста контрол берёт из `fieldBox` — у пяти полей на оболочке они одни.
 *
 * КОНВЕНЦИЯ РАЗМЕЩЕНИЯ. Всплывшая метка выходит ЗА верхнюю границу поля примерно на 8px (она
 * `-translate-y-1/2` от `top-0`, а рамка-fieldset поднята на 5px), и в поток эти пиксели не входят:
 * поле «занимает» меньше места, чем видно. Поэтому стек полей обязан задавать внешний зазор —
 * `space-y-3` и больше у контейнера (или `gap-3` у сетки). Без него метка нижнего поля садится на
 * подпись/рамку верхнего: так счётчик «Показано N из M» наехал на метку селекта в диалоге нового
 * источника (issue #727).
 *
 * Внутренний отступ самому компоненту НЕ добавлять: поле живёт и одиночным (в ряду, в ячейке
 * таблицы), где лишний воздух сверху разъедет уже выверенные раскладки — а их десятки.
 */
/**
 * Знак ошибки поля ([UI-69]): ошибка видна не только цветом. У поля формы — 24, текст ошибки стоит под
 * полем; у плотного и клетки — 20 с подсказкой, потому что места под полем нет. Для диктора знак скрыт: текст
 * ошибки он читает через `aria-describedby` поля.
 *
 * Ставит его оболочка. Контролу, у которого хвост свой (календарь даты), оболочку открывают `markInside`:
 * тогда знак она отдаёт ему через `FieldMarkContext`, и он ставит его перед хвостом — двух знаков у поля не
 * бывает. Тем же компонентом рисует свой знак ошибка набранного у сегментов без оболочки (`SegmentProblemMark`).
 */
export function FieldErrorMark({ density = 'form', message }: { density?: FieldDensity; message?: string | null }) {
  const small = density !== 'form';
  const mark = (
    <span data-field-error-mark aria-hidden
      className={`flex shrink-0 items-center text-error ${small ? 'pointer-events-auto' : ''}`}>
      <Icon icon={ErrorIcon} size={small ? 20 : 24} />
    </span>
  );
  return small && message ? <Tooltip content={message}>{mark}</Tooltip> : mark;
}

/**
 * Знак «со скана, не проверено» ([UI-88]): значок 18 цвета `warning` с подсказкой, без кнопки — действия у
 * поля со скана нет, открыть скан предлагает экран. Указатель ловит ради подсказки. Для диктора скрыт: пометку
 * он слышит в имени поля (`SCAN_NOTE` в подписи). Ставит его оболочка — перед знаком ошибки, ближе к значению.
 *
 * Фокуса знак не получает — остановка Tab у каждого поля со скана была бы шумом. Подсказку он поэтому показывает
 * ещё и пока фокус в его поле (`open`): с клавиатуры и касанием её иначе не увидеть. У отключённого поля знак
 * гаснет вместе с текстом и подсказки не даёт (`SCAN_DISABLED` у оболочки): править нельзя, обещать правку — тоже.
 */
export function FieldScanMark({ open = false }: { open?: boolean }) {
  return (
    <Tooltip content={SCAN_TOOLTIP} open={open}>
      <span data-field-scan-mark aria-hidden className="pointer-events-auto flex shrink-0 items-center text-warning">
        <Icon icon={DocumentScanner} size={18} />
      </span>
    </Tooltip>
  );
}

const SCAN_TOOLTIP = 'Со скана, не проверено. Правка снимает метку';
const NOTE_BLOCK: CSSProperties = { display: 'block' };
// Отключённое поле ([UI-64]) гасит текст `disabled-content` контрола, а знаку цвет задан свой — гасим и его, тем же
// on-surface 38 %, и снимаем указатель: подсказка «Правка снимает метку» у поля, которое не правится, лжёт. Признак —
// селектором, как у рамки: `:disabled` у контролов, `data-disabled` у составных (дата). Строкой целиком (Tailwind).
const SCAN_DISABLED = '[&:has(:disabled)_[data-field-scan-mark]]:text-on-surface/38 [&:has(:disabled)_[data-field-scan-mark]]:pointer-events-none '
  + '[&:has([data-disabled])_[data-field-scan-mark]]:text-on-surface/38 [&:has([data-disabled])_[data-field-scan-mark]]:pointer-events-none';

export interface OutlinedFieldProps {
  label: string;
  required?: boolean;
  /** Красная рамка без сообщения (сообщение рисует вызывающий код). */
  invalid?: boolean;
  /** Сообщение об ошибке под полем; заодно красит рамку. */
  error?: string;
  /** Вспомогательный текст под полем (напр. пример ввода) — скрывается при наличии `error`. */
  hint?: string;
  /**
   * id подписи под полем — контрол ссылается на неё `aria-describedby` (issue #1468): иначе пояснение
   * и ошибку под рамкой скринридер с полем не связывает. Стоит на той подписи, что видна.
   */
  hintId?: string;
  raise?: 'auto' | 'always';
  /** Только для `raise="always"`: подсветить рамку и метку как при фокусе. */
  focused?: boolean;
  /** id управляемого контрола — метка станет `<label for>`. Для кнопок-триггеров НЕ задавать:
   *  щелчок по подписи открывал бы модалку. Там доступное имя связывают через `labelId`. */
  htmlFor?: string;
  /** id самой метки — для `aria-labelledby` у контролов, которым `<label for>` не годится. */
  labelId?: string;
  /**
   * Значение показано, но не правится (issue #958). Отмечается обводкой `outline-variant` без подложки
   * ([UI-69], выбор владельца 31.10.2026): у MD3 залитое поле значит «правится», а приглушение —
   * «отключено».
   *
   * ⚠️ Это НЕ `disabled`: метка и фокус остаются обычными. Поле доступно — в него встают клавиатурой,
   * значение выделяют и копируют; другой только обводка, и она говорит «сюда не пишут», а не «сейчас
   * недоступно».
   */
  readOnly?: boolean;
  /** Поле формы (56, подпись в вырезе), плотное (40, без выреза) или клетки (40, без рамки) — см. `fieldBox`. */
  density?: FieldDensity;
  /**
   * Правый адорнмент (например «глаз» пароля). Хвост — место XS ([UI-68], sharedui-md3-10): кнопка-иконка
   * в нём 32 при мыши и 40 при касании — класс места ставит обёртка, экран размера не пишет. Отступ текста
   * под хвост держит само поле: однострочное — `fieldBox(density, { trailing: true })`, многострочная
   * область — `fieldEnd` у своей обёртки. Подпись в покое оболочка сама кончает до хвоста (`fieldLabelRest`).
   */
  trailing?: ReactNode;
  /**
   * В хвосте перед кнопкой стоит ещё знак 18 — замок запертого поля рядом с кнопкой привязки ([UI-86]).
   * Ширину хвоста оболочка из разметки не выводит: ей нужно знать её до отрисовки, для подписи в покое.
   * Место — строка `markButton` таблицы `TRAIL` в `fieldBox`; знак и кнопка — фрагментом (`FieldTrailingProps`).
   */
  trailingMark?: boolean;
  /**
   * Значение со скана, не проверено ([UI-88]): знак «со скана» перед знаком ошибки и приписка к подписи для
   * диктора. Место знака — та же таблица `TRAIL` (`fieldBox`, свойство `fromScan`), что и у остального хвоста.
   * Поле берёт значение из `useFieldScan`: тот снимает пометку правкой и даёт имя контролу без подписи. Рядом с
   * замком (`trailingMark`) знака нет — места под третий знак хвост не держит.
   */
  fromScan?: boolean;
  /**
   * Хвост живёт внутри контрола (календарь даты, стрелка выбора поверх его триггера): знаки поля — «со скана» и
   * ошибки — оболочка отдаёт ему `FieldMarkContext`.
   */
  markInside?: boolean;
  /** Классы внешней обёртки (поле + подпись под ним). */
  containerClassName?: string;
  children: ReactNode;
}

export function OutlinedField({
  label, required, invalid, error, hint, hintId, raise = 'auto', focused, htmlFor, labelId,
  readOnly, density = 'form', trailing, trailingMark, fromScan = false, markInside, containerClassName = '', children,
}: OutlinedFieldProps) {
  const bad = !!error || invalid;
  // Подпись в вырезе есть только у поля формы; у плотного и клетки она для диктора, а под полем места нет.
  const dense = density !== 'form';
  const cell = density === 'cell';
  const peerFocus = raise === 'auto';
  // У плотного поля фокус виден по рамке, а подпись остаётся скрытой.
  const auto = peerFocus && !dense;
  const scan = fromScan && !trailingMark;
  const markHere = bad && !markInside;
  const scanHere = scan && !markInside;
  // Фокус внутри поля открывает подсказку знака «со скана» (`FieldScanMark`). Внутри — по разметке, а не по
  // всплытию React: оно приносит и фокус из портала (открытый список, календарь), а там подсказка мешала бы.
  // Фокус, поставленный открывшимся слоем, — не зов (`layerFocus.ts`): первый Esc достался бы подсказке, а не окну.
  const [focusIn, setFocusIn] = useState(false);
  // Без пометки обработчиков нет — и запомненный фокус сбрасывается, чтобы вернувшаяся пометка не открылась сама.
  if (!scan && focusIn) setFocusIn(false);
  const scanFocus = scan ? {
    onFocus: (e: FocusEvent<HTMLDivElement>) => setFocusIn(e.currentTarget.contains(e.target) && !isLayerFocus()),
    onBlur: (e: FocusEvent<HTMLDivElement>) => {
      if (!e.currentTarget.contains(e.relatedTarget as Node | null)) setFocusIn(false);
    },
  } : {};
  const scanMark = <FieldScanMark open={focusIn} />;

  // peer-* реагируют только на СОСЕДЕЙ input'а, поэтому реакцию на фокус/заполнение вешаем на
  // fieldset (он сосед) и целим вложенный legend через [&>legend].
  const rest = readOnly ? 'border-outline-variant' : 'border-outline';
  const borderColor = bad
    ? 'border-error'
    : peerFocus ? `${rest} peer-focus:border-primary`
      : focused ? 'border-primary' : rest;
  const borderWidth = peerFocus ? 'peer-focus:border-2' : focused ? 'border-2' : '';
  // Наведение — обводка `on-surface` (MD3). Не у фокуса, ошибки, отключённого и поля для чтения: им своя.
  const hover = bad || readOnly || focused || cell ? ''
    : '[&:hover:not(:focus-within):not(:has(:disabled))>fieldset]:border-on-surface';
  // Отключённое — рамка on-surface 12 % ([UI-64]), как у плотной даты; текст гасит `disabled-content` контрола.
  // Селектором по контролу, а не пропом: `disabled` оболочке не передают, он живёт на самом поле.
  const disabledFrame = '[&:has(:disabled)>fieldset]:border-on-surface/12';
  // Вырез раскрывает legend, а он ВНУТРИ fieldset — соседом input'у он не приходится, поэтому
  // peer-варианты вешаем на fieldset и целим вложенный legend через [&>legend].
  const legendWidth = auto ? 'max-w-[0.01px]' : 'max-w-full';
  const legendOpener = auto
    ? 'peer-focus:[&>legend]:max-w-full peer-[:not(:placeholder-shown)]:[&>legend]:max-w-full'
    : '';
  const labelColor = bad
    ? 'text-error'
    : auto ? 'text-on-surface-variant peer-focus:text-primary'
      : focused ? 'text-primary' : 'text-on-surface-variant';
  // В `auto` метка стоит по центру тем же `body-large`, что и текст, и уезжает наверх; в `always` она
  // уже наверху.
  const labelPosition = auto
    ? 'top-1/2 -translate-y-1/2 text-body-large peer-focus:top-0 peer-focus:text-body-small '
      + 'peer-[:not(:placeholder-shown)]:top-0 peer-[:not(:placeholder-shown)]:text-body-small'
    : 'top-0 -translate-y-1/2 text-body-small';
  // Метка в покое стоит на месте текста и кончается там же, где он: справа знак ошибки и хвост. Наверху,
  // в вырезе, ей ничего не мешает — там ограничение одно, рамка.
  const labelWidth = !auto ? 'max-w-[calc(100%-1.5rem)]'
    : `${fieldLabelRest({ trailing: !!trailing, trailingMark, fromScan: scanHere })} ${RAISED_WIDTH}`;

  // Звёздочка — знак для глаз, а не часть имени поля (issue #1291): обязательность читалке называет сам
  // контрол (`required` / `aria-required`), а текст подписи «Номер*» ломал бы поиск поля по его имени.
  // Поэтому она рисуется псевдоэлементом: в тексте подписи её нет.
  // ⚠️ Отсюда долг каждого поля на этой оболочке: донести `required` до своего контрола. У `DateField`
  // и `TypePickerField` он не доходил, и обязательность для чтения с экрана пропадала (ревью PR #1301).
  const star = required ? " after:ml-0.5 after:text-error after:content-['*']" : '';
  const labelClass = dense ? 'sr-only'
    : `absolute left-3 px-1 pointer-events-none transition-all ease-standard block ${labelWidth} truncate ${labelColor} ${labelPosition}${star}`;
  const markStyle = markHere ? { '--field-mark': MARK_SPACE[density] } as CSSProperties : undefined;
  // Знаки для контрола со своим хвостом: условие и размер — здесь, ставит он сам (`FieldMarkContext`).
  const innerMark = markInside && (bad || scan)
    ? <>{scan && scanMark}{bad && <FieldErrorMark density={density} message={error} />}</>
    : null;
  // Пометка «со скана» — в имени поля, для диктора ([UI-88]): подпись — его имя у `<label for>` и `aria-labelledby`.
  // Только у связанной подписи: несвязанная (дата — имя её группе даёт `aria-label`) никому имени не даёт, а читая
  // подряд, диктор услышал бы приписку и в ней, и в имени группы. В вырез рамки (`legend`) не идёт — вырез стал бы
  // шире подписи. `display: block` — то, что браузер и так
  // вычисляет для `sr-only` (абсолютное положение делает элемент блочным), а блок отделяется в имени пробелом.
  // Сказано явно для движков без стилей Tailwind (jsdom): у строчного элемента ведущий пробел в имени срезается,
  // и имя выходило «Номер(со скана…)». Пробел перед span не годится: он виден перед звёздочкой обязательного.
  const labelText = <>{label}{scan && (htmlFor || labelId) && <span className="sr-only" style={NOTE_BLOCK}>({SCAN_NOTE})</span>}</>;

  // У плотного поля текста под ним нет и места нет: ошибку и пояснение диктор читает, глаз видит знак.
  const below = error || hint;
  const belowClass = dense ? 'sr-only'
    : `mt-1 px-1 text-body-small ${error ? 'text-error' : 'text-on-surface-variant'}`;

  return (
    <div className={containerClassName}>
      <div className={`relative ${hover} ${disabledFrame} ${scan ? SCAN_DISABLED : ''} ${cell ? cellLine({ focused, bad }) : ''}`}
        style={markStyle} {...scanFocus}>
        <FieldMarkContext.Provider value={innerMark}>{children}</FieldMarkContext.Provider>
        {/* Рамка с вырезом: fieldset даёт границу, legend прорезает верх под меткой. Ширина legend
            и есть вырез — она же анимируется, когда метка всплывает. У плотного поля выреза нет.
            `min-w-0` обязателен: у fieldset по умолчанию `min-inline-size: min-content`, и всплывшая
            подпись (legend без переноса) растягивала рамку на всю длину текста — в узкой ячейке формы
            (две колонки на телефоне) рамка вылезала за поле и заходила на соседнее (sharedui-md3-19). */}
        {!cell && <fieldset aria-hidden
          className={`pointer-events-none absolute inset-x-0 bottom-0 ${dense ? 'top-0' : 'top-[-5px]'} m-0 min-w-0 rounded-xs border px-3 transition-colors ease-standard ${borderColor} ${borderWidth} ${legendOpener}`}>
          {!dense && (
            <legend className={`h-2.5 w-auto whitespace-nowrap p-0 text-body-small invisible transition-[max-width] duration-100 ease-standard ${legendWidth}`}>
              <span className="inline-block px-1 opacity-0">{label}{required ? ' *' : ''}</span>
            </legend>
          )}
        </fieldset>}
        {/* У клетки подписи нет вовсе: имя несёт сам контрол (`aria-label`) — текстом в клетке подпись вошла бы
            в текст строки, в копирование и в сверку строк. */}
        {cell ? null
          : htmlFor ? <label id={labelId} htmlFor={htmlFor} className={labelClass}>{labelText}</label>
            : <span id={labelId} className={labelClass}>{labelText}</span>}
        {/* Слот хвоста: знак «со скана», знак ошибки, за ними адорнмент. Сам слот щелчков не ловит — под ним поле, а хвост
            получает их сам (`contents` не даёт обёртке своего прямоугольника). Стоит по первой строке, а не
            по середине рамки: у поля в одну строку это одно и то же, а у многострочного (`TextAreaField`)
            середина — посреди текста. */}
        {(scanHere || markHere || trailing) && (
          <div className={`pointer-events-none absolute right-2 ${dense ? 'top-5' : 'top-7'} -translate-y-1/2 z-10 flex items-center gap-1 ${ICON_BUTTON_XS}`}>
            {scanHere && scanMark}
            {markHere && <FieldErrorMark density={density} message={error} />}
            {trailing && <span className="contents pointer-events-auto">{trailing}</span>}
          </div>
        )}
      </div>
      {below ? <p id={hintId} className={belowClass}>{below}</p> : null}
    </div>
  );
}
