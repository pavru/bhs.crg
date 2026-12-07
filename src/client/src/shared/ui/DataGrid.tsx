import { Fragment, useLayoutEffect, useMemo, useRef, type CSSProperties, type DragEvent, type KeyboardEvent, type ReactNode } from 'react';
import { Link } from 'react-router';
import { Icon } from './Icon';
import { ArrowDownward, ArrowOutward, ArrowUpward, Close, LinkOff, VisibilityOff } from './icons';
import {
  dtCard, dtDensity, dtDensityCompact, dtLine, dtNum, dtPinnedCell, dtRow, dtRowTone, dtSection, dtTable,
  dtTd, dtTdCompact, dtTh, dtThCompact,
} from './dataTable';
import { markScrolled, useStickyPadding } from './dataTableScroll';
import { fixedTableMinWidth } from './dataGridLayout';
import {
  ABSENT_CELL_HINT, DATA_GRID_STATES, cellKind,
  type ColumnUnavailable, type GridState,
} from './dataGridStates';
import { Tooltip } from './Tooltip';
import { TruncatedTips } from './TruncatedTips';

/**
 * Общая сетка данных (задача G1a этапа 2, issue #1088, ТЗ CORE-33). Первый потребитель —
 * предпросмотр наборов данных; на ней же собран экран таблицы модуля (G1e, issue #1092).
 *
 * Чем она отличается от разметки `<table>` с классами `dataTable`: колонки ей ОБЪЯВЛЯЮТ, а не
 * выводятся из строк, и каждое «ничего не видно» она называет своим состоянием
 * (`dataGridStates`). Выводить колонки из первой строки — значит терять колонки, которых в ней
 * случайно нет, и путать отсутствующее поле с пустым значением.
 *
 * Сортировка, итоговая строка, закреплённые колонки и открытие строки — по желанию потребителя:
 * сетка их только рисует и сообщает о щелчке, а что по чему отсортировано и что открыто, знает
 * экран. Предпросмотру набора они не нужны, и без этих свойств сетка та же, что была.
 */

export interface DataGridColumn<Row = Record<string, unknown>> {
  key: string;
  label: string;
  /**
   * Что стоит в шапке вместо подписи — когда рядом с ней нужно ещё что-то (число показанного из
   * всего). Подпись остаётся именем колонки: по ней колонку называют подсказки и действия шапки.
   */
  header?: ReactNode;
  /** Почему значений колонки не видно; null — видно. */
  unavailable?: ColumnUnavailable | null;
  /**
   * Причина закрытой колонки словами экрана — вместо общей подсказки состояния: «нужно право «видеть
   * себестоимость сметы»». Общая подсказка говорит, ЧТО случилось, а экран, знающий имя права, — чего не
   * хватает, и человек идёт к администратору с названием, а не с «каким-то правом».
   */
  unavailableHint?: string;
  align?: 'left' | 'right';
  /**
   * Клетка по строке целиком (#1354) — когда в ней не значение поля, а составное: ссылка, пометка,
   * действие, две строки текста. Нет — клетка рисует значение `row[key]` со всеми различиями
   * «поля нет» и «пусто». У закрытой колонки (`unavailable`) не вызывается: та называет причину.
   */
  cell?: (row: Row, index: number) => ReactNode;
  /** Ширина колонки классом Tailwind (`w-36`); нет — колонка делит остаток. */
  width?: string;
  /**
   * Длинный текст переносится, а не растягивает колонку. Есть хоть одна такая колонка — клетки
   * всех строк прижаты к верху: многострочная клетка рядом с выровненными по центру читается плохо.
   */
  wrap?: boolean;
  /** Подсказка шапки — например, полный путь поля, когда в шапке стоит только его последнее имя. */
  hint?: string;
  /**
   * Над колонкой — общая шапка соседних колонок с тем же `group.key` (двухэтажная шапка: поля одного
   * вложенного объекта). Колонка без группы занимает оба этажа.
   */
  group?: { key: string; label: string; hint?: string };
  /** Клетка — заголовок строки (`<th scope="row">`): по ней читалка экрана называет строку. */
  rowHeader?: boolean;
  /**
   * В клетке свои действия (кнопки, меню): щелчок в ней строку не открывает. Нужна только у сетки,
   * строку которой открывают (`onRowOpen`).
   */
  interactive?: boolean;
}

/**
 * Перестановка строк перетаскиванием. Что тащат и куда ляжет, знает экран — сетка тащимую строку
 * приглушает, а место, куда она ляжет, отмечает чертой.
 */
export interface DataGridDrag {
  /** Номер строки, которую тащат; null — не тащат ничего. */
  dragging: number | null;
  /** Куда ляжет: перед строкой с этим номером; число строк — после последней. */
  target: number | null;
  onOver: (event: DragEvent, index: number) => void;
  onDrop: () => void;
}

export interface DataGridSort {
  column: string;
  descending: boolean;
}

const COLUMN_ICON: Record<ColumnUnavailable, ReactNode> = {
  'no-right': <Icon icon={VisibilityOff} size={18} aria-hidden />,
  removed: <Icon icon={LinkOff} size={18} aria-hidden />,
};

/**
 * Значение одной клетки — с теми же различиями, что в сетке: колонка без значений, поля нет в
 * строке, значение пустое. Вынесено, чтобы и вертикальная раскладка (одна запись «поле — значение»)
 * говорила то же самое, а не печатала пустоту по-своему.
 */
export function DataGridValue<Row>({ row, column, renderValue }: {
  row: Record<string, unknown>;
  column: DataGridColumn<Row>;
  renderValue?: (value: unknown) => ReactNode;
}) {
  const kind = cellKind(row, column.key);
  if (column.unavailable) {
    const state = DATA_GRID_STATES[column.unavailable];
    const hint = column.unavailableHint ?? state.hint;
    // Значение у такой колонки бывает (строки таблицы генерация пишет и вне схемы) — тогда оно
    // видно, но приглушено и с причиной. Нет значения — клетка называет причину, а не пустует.
    if (kind === 'value')
      return <Tooltip content={hint}><span className="text-on-surface-variant">{renderValue ? renderValue(row[column.key]) : String(row[column.key])}</span></Tooltip>;
    return <Tooltip content={hint}><span className="text-on-surface-variant italic">{state.title}</span></Tooltip>;
  }
  switch (kind) {
    case 'absent':
      return <Tooltip content={ABSENT_CELL_HINT}><span className="text-on-surface-variant" aria-label={ABSENT_CELL_HINT}>—</span></Tooltip>;
    // Пустое значение — пустая клетка: так его читает любой, кто видел таблицу. Слово «null» на
    // экране было отладочным выводом, а не ответом.
    case 'empty':
      return null;
    default:
      return <>{renderValue ? renderValue(row[column.key]) : String(row[column.key])}</>;
  }
}

export function DataGrid<Row extends object>({
  columns, rows, state, renderValue, rowKey, framed = true, className = '', density = 'regular',
  sort, onSort, sortable, footer, pinned = 0, onRowOpen, rowOpen, rowLink, onRemoveColumn, emphasized, tone, fixed = false,
  section, detail, drag,
}: {
  columns: DataGridColumn<Row>[];
  rows: Row[];
  /**
   * Почему строк нет. `module-off` перекрывает строки целиком; остальные показываются, когда строк
   * нет, — по умолчанию `no-data`. Передавать `filtered-out` — дело экрана: только он знает, что
   * отбор был.
   */
  state?: GridState;
  renderValue?: (value: unknown, column: DataGridColumn<Row>) => ReactNode;
  rowKey?: (row: Row, index: number) => string;
  /** Своя рамка-карточка; false — сетка внутри чужой карточки (иначе рамка в рамке). */
  framed?: boolean;
  className?: string;
  /** `compact` — в окне и боковом листе: шапка 48 и строка не ниже 40 вместо 56 / 48, теснее клетки. */
  density?: 'regular' | 'compact';
  /** По чему отсортировано — стрелкой в шапке; при нескольких ключах рядом стоит их порядок. */
  sort?: DataGridSort[];
  /** Щелчок по шапке. `additive` — с Shift: добавить колонку к сортировке, а не заменить её. */
  onSort?: (column: DataGridColumn<Row>, additive: boolean) => void;
  /** По каким колонкам сортируют; нет — по всем, у которых есть значения. */
  sortable?: (column: DataGridColumn<Row>) => boolean;
  /** Что стоит под колонкой в итоговой строке. Нет свойства — итоговой строки нет вовсе. */
  footer?: (column: DataGridColumn<Row>) => ReactNode;
  /** Сколько первых колонок закреплено слева: при прокрутке вбок они остаются на месте. */
  pinned?: number;
  /** Строку открывают — щелчком либо Enter / пробелом на ней. */
  onRowOpen?: (row: Row, index: number) => void;
  /** Какая строка сейчас открыта — она подсвечена. */
  rowOpen?: (row: Row, index: number) => boolean;
  /**
   * Куда ведёт строка: ссылка стоит в её первой клетке — та закрепляется первой и не уезжает вбок.
   * Настоящая ссылка, а не щелчок по строке: её открывают в новой вкладке и до неё доходят
   * клавишей Tab. null — этой строке вести некуда, и ссылки у неё нет.
   */
  rowLink?: (row: Row, index: number) => { to: string; label: string } | null;
  /**
   * Убрать колонку, которой в типе больше нет. Действие стоит в шапке такой колонки: она не
   * исчезает сама, но и держать её на экране человек не обязан.
   */
  onRemoveColumn?: (column: DataGridColumn<Row>) => void;
  /** Строка выделена начертанием — например, названная отбором. Цвет и жирность читалка не
   *  произносит: смысл выделения экран обязан назвать и словом (своей колонкой). */
  emphasized?: (row: Row, index: number) => boolean;
  /**
   * Строка помечена тоном — например, изменилась, пока человек смотрел. Тон — заливка строки; как
   * и у начертания, смысл пометки экран называет и словами.
   */
  tone?: (row: Row, index: number) => 'warning' | null;
  /**
   * Фиксированная раскладка: ширины берутся из шапки (`width`), а не из содержимого. Нужна, когда
   * в клетке обрезается длинный текст (`truncate`): при обычной раскладке клетка растягивается по
   * содержимому, обрезка не работает, и правые колонки уезжают за край (#680). Колонки без ширины
   * не сжимаются уже `FLEX_COLUMN_MIN`: когда ширины не помещаются (телефон), таблица прокручивается вбок.
   */
  fixed?: boolean;
  /**
   * Строка — заголовок группы строк («Стройки», «Вне строек»): одна клетка во всю ширину
   * (`<th scope="rowgroup">`), клетки колонок у неё не рисуются. null — обычная строка.
   */
  section?: (row: Row, index: number) => ReactNode | null;
  /** Содержимое раскрытой строки. Отдельная клетка во всю ширину сразу под строкой данных. */
  detail?: (row: Row, index: number) => ReactNode | null;
  /**
   * Строки переставляют перетаскиванием. Номера здесь, как и во всех свойствах по строке, — места в
   * `rows`, заголовки групп (`section`) тоже в счёт: у них свои места в том же массиве.
   */
  drag?: DataGridDrag;
}) {
  const shown = state === 'module-off' ? [] : rows;
  const empty = shown.length === 0 ? DATA_GRID_STATES[state ?? 'no-data'] : null;
  const pinCount = Math.min(Math.max(pinned, 0), columns.length);
  const table = usePinOffsets(pinCount, columns.map(c => c.key).join('|'));
  const grouped = columns.some(c => c.group);
  // Наименьшая ширина фиксированной раскладки — по ширинам колонок, а не по их объектам: экран обычно
  // собирает колонки заново на каждую отрисовку, ширины же у них те же.
  const widths = fixed && columns.length > 0 ? columns.map(c => c.width ?? '').join('|') : null;
  const minWidth = useMemo(() => (widths === null ? undefined
    : fixedTableMinWidth(widths.split('|').map(width => ({ width })))), [widths]);
  useStickyPadding(table, `${grouped}|${footer !== undefined}`);
  const compact = density === 'compact';
  const th = compact ? dtThCompact : dtTh;
  const td = compact ? dtTdCompact : dtTd;
  const top = columns.some(c => c.wrap) ? 'align-top' : '';

  // Закреплённая клетка липнет к левому краю и лежит НАД соседями: слой задан стилем, а не классом —
  // у шапки уже есть свой класс слоя, и два класса на одно свойство спорили бы порядком в CSS.
  const pin = (index: number) => (index < pinCount ? `sticky ${index === pinCount - 1 ? 'border-r' : ''}` : '');
  const pinStyle = (index: number, layer: number) => (index < pinCount
    ? { left: `var(--pin-${index}, 0px)`, zIndex: layer }
    : undefined);

  // Двухэтажная шапка: колонки с группой стоят на втором этаже, и он липнет под первым, а не на
  // него — иначе при прокрутке подписи полей уходили бы под имена групп. Высоту этажа обёртка держит
  // переменной `--dt-head` (dataTable): число задано там один раз.
  const lower: CSSProperties = { top: 'var(--dt-head)' };

  const head = (c: DataGridColumn<Row>, i: number, extra?: { rowSpan?: number; style?: CSSProperties }) => {
    const reason = c.unavailable ? DATA_GRID_STATES[c.unavailable] : null;
    const order = sort?.findIndex(s => s.column === c.key) ?? -1;
    const sorted = order >= 0 ? sort![order] : null;
    const canSort = onSort && (sortable ? sortable(c) : !c.unavailable);
    const label = (
      <span className={`inline-flex items-center gap-1 ${reason ? 'text-on-surface-variant' : ''}`}>
        {c.unavailable && COLUMN_ICON[c.unavailable]}
        <span className={c.unavailable === 'removed' ? 'line-through' : ''}>{c.header ?? c.label}</span>
        {sorted && (sorted.descending ? <Icon icon={ArrowDownward} size={18} aria-hidden /> : <Icon icon={ArrowUpward} size={18} aria-hidden />)}
        {sorted && sort!.length > 1 && <span className="text-label-small text-on-surface-variant">{order + 1}</span>}
      </span>
    );
    return (
      <Tooltip key={c.key} content={reason ? c.unavailableHint ?? reason.hint : c.hint}>
        <th data-pin={i < pinCount ? i : undefined} rowSpan={extra?.rowSpan}
          className={`${th} ${c.align === 'right' ? 'text-right' : ''} ${c.width ?? ''} ${pin(i)}`}
          style={{ ...extra?.style, ...pinStyle(i, 30) }}
          aria-sort={!canSort ? undefined : !sorted ? 'none' : sorted.descending ? 'descending' : 'ascending'}>
          {canSort ? (
            <Tooltip content="Сортировать. С Shift — добавить колонку к сортировке">
            <button type="button" onClick={e => onSort(c, e.shiftKey)}
                className="rounded-xs state-layer focus-ring">
                {label}
              </button>
          </Tooltip>
          ) : label}
          {c.unavailable === 'removed' && onRemoveColumn && (
            <Tooltip content="Убрать колонку">
            <button type="button" onClick={() => onRemoveColumn(c)}
                aria-label={`Убрать колонку «${c.label}»`}
                className="ml-1 align-middle rounded-xs text-on-surface-variant state-layer [--_state-color:var(--color-error)] focus-ring">
                <Icon icon={Close} size={18} aria-hidden />
              </button>
          </Tooltip>
          )}
        </th>
      </Tooltip>
    );
  };

  return (
    <div className={`${framed ? dtCard : 'overflow-auto'} ${compact ? dtDensityCompact : dtDensity} ${className}`}
      onScroll={markScrolled}>
      {/* Фиксированная раскладка не уже суммы колонок и минимума гибких: на узком экране таблица
          прокручивается вбок, а не сжимает наименование в ноль (dataGridLayout). */}
      <table ref={table} className={`${dtTable} ${fixed ? 'table-fixed' : ''}`}
        style={minWidth ? { minWidth } : undefined}>
        {/* Ширины фиксированной раскладки — колонками: `table-fixed` читает их из <col> либо из ПЕРВОЙ строки
            шапки, а в двухэтажной шапке там стоят группы со своим colSpan, и ширины полей под ними пропадали. */}
        {fixed && <colgroup>{columns.map(c => <col key={c.key} className={c.width} />)}</colgroup>}
        <thead>
          <tr>
            {columns.map((c, i) => {
              if (!c.group) return head(c, i, grouped ? { rowSpan: 2 } : undefined);
              if (columns[i - 1]?.group?.key === c.group.key) return null;
              let span = 1;
              while (columns[i + span]?.group?.key === c.group.key) span++;
              return (
                // Закреплена первая колонка группы — закреплена и её шапка: иначе имя группы уезжало бы
                // вбок, а подписи полей под ним стояли на месте.
                <Tooltip key={`group:${c.group.key}:${i}`} content={c.group.hint}>
                  <th colSpan={span} scope="colgroup"
                    className={`${th} text-center ${pin(i)}`} style={pinStyle(i, 30)}>
                    {c.group.label}
                  </th>
                </Tooltip>
              );
            })}
          </tr>
          {grouped && (
            <tr>
              {columns.map((c, i) => (c.group ? head(c, i, { style: lower }) : null))}
            </tr>
          )}
        </thead>
        <tbody>
          {empty ? (
            <tr>
              <td colSpan={Math.max(columns.length, 1)} className={`${td} text-center py-4`}>
                <div className="text-body-medium text-on-surface-variant">{empty.title}</div>
                <div className="text-body-small text-on-surface-variant">{empty.hint}</div>
              </td>
            </tr>
          ) : shown.map((row, i) => {
            const key = rowKey ? rowKey(row, i) : i;
            const heading = section?.(row, i) ?? null;
            if (heading !== null) {
              return (
                <tr key={key}>
                  <th scope="rowgroup" colSpan={Math.max(columns.length, 1)}
                    className={`${dtSection} ${compact ? 'px-2' : 'px-3'}`}>
                    {heading}
                  </th>
                </tr>
              );
            }
            const open = rowOpen?.(row, i) ?? false;
            const link = rowLink?.(row, i) ?? null;
            const strong = emphasized?.(row, i) ?? false;
            const marked = !open && tone?.(row, i) === 'warning';
            // Черта там, куда ляжет тащимая строка: над строкой либо под последней. Тенью (утилита
            // drop-mark-*, index.css), а не рамкой — рамка сдвинула бы строки на её толщину, и строка
            // уехала бы из-под курсора.
            const dropMark = !drag || drag.dragging === null ? ''
              : drag.target === i ? 'drop-mark-before'
              : drag.target === shown.length && i === shown.length - 1 ? 'drop-mark-after'
              : '';
            // Строка — именованная группа `group/row`: действия строки, видимые по наведению,
            // проявляются классом `group-hover/row:` и не путаются с группами внутри клетки.
            const expanded = detail?.(row, i) ?? null;
            const rowElement = (
              <tr
                className={`group/row ${dtRow} ${open ? dtRowTone.open : marked ? dtRowTone.warning : dtRowTone.plain} ${onRowOpen ? 'cursor-pointer focus-ring-inset' : ''} ${strong ? 'font-medium' : ''} ${dropMark}`}
                data-dragging={drag?.dragging === i || undefined}
                {...(drag ? {
                  onDragOver: (e: DragEvent) => drag.onOver(e, i),
                  onDrop: drag.onDrop,
                } : {})}
                {...(onRowOpen ? {
                  tabIndex: 0,
                  // aria-current, а не aria-selected: у строки таблицы выбора нет, а «открыта сейчас» — есть.
                  'aria-current': open || undefined,
                  onClick: () => { if (!selectingText()) onRowOpen(row, i); },
                  onKeyDown: (e: KeyboardEvent) => {
                    if (e.target !== e.currentTarget || (e.key !== 'Enter' && e.key !== ' ')) return;
                    e.preventDefault();
                    onRowOpen(row, i);
                  },
                } : {})}>
                {columns.map((c, ci) => {
                  const Cell = c.rowHeader ? 'th' : 'td';
                  const content = (
                    <>
                      {/* Щелчок по ссылке строку не открывает: это другое действие, и панель, мелькнувшая
                          перед уходом со страницы, осталась бы открытой по возвращении «назад». */}
                      {ci === 0 && link && (
                        <Tooltip content={link.label}>
                          <Link to={link.to} aria-label={link.label}
                            onClick={e => e.stopPropagation()}
                            className="mr-1.5 inline-flex align-middle rounded-xs text-on-surface-variant state-layer focus-ring">
                            <Icon icon={ArrowOutward} size={18} aria-hidden />
                          </Link>
                        </Tooltip>
                      )}
                      {c.cell && !c.unavailable ? c.cell(row, i) : (
                        <DataGridValue row={row as Record<string, unknown>} column={c}
                          renderValue={renderValue ? v => renderValue(v, c) : undefined} />
                      )}
                    </>
                  );
                  // Цвет текста клетка не задаёт: он у строки (`--dt-row-fg`), иначе открытая строка не
                  // стала бы on-secondary-container.
                  return (
                    <Cell key={c.key} style={pinStyle(ci, 5)} scope={c.rowHeader ? 'row' : undefined}
                      // Щелчок в клетке с действиями — это действие, а не «открыть строку».
                      onClick={c.interactive ? e => e.stopPropagation() : undefined}
                      className={`${td} ${top} ${c.wrap ? 'break-words' : 'whitespace-nowrap'} `
                        + `${c.rowHeader ? 'text-left [font-weight:inherit]' : ''} ${c.align === 'right' ? dtNum : ''} `
                        + `${pin(ci)} ${ci < pinCount ? dtPinnedCell : ''}`}>
                      {top ? <div className={dtLine}><div className="min-w-0 flex-1">{content}</div></div> : content}
                    </Cell>
                  );
                })}
              </tr>
            );
            return (
              <Fragment key={key}>
                {rowElement}
                {expanded !== null && <tr><td colSpan={Math.max(columns.length, 1)}
                  className="bg-surface-container-low px-3 py-2">{expanded}</td></tr>}
              </Fragment>
            );
          })}
        </tbody>
        {footer && (
          <tfoot>
            <tr>
              {columns.map((c, i) => {
                const Cell = c.rowHeader ? 'th' : 'td';
                return (
                  <Cell key={c.key} style={pinStyle(i, 30)} scope={c.rowHeader ? 'row' : undefined}
                    // Итог — на surface-container без черты над ним (вариант А, 02.11.2026), высотой со строку.
                    className={`sticky bottom-0 z-10 bg-surface-container h-(--dt-row) ${compact ? 'px-2' : 'px-3'} py-1 text-label-large text-on-surface `
                      + `whitespace-nowrap align-middle ${c.rowHeader ? 'text-left' : ''} ${c.align === 'right' ? dtNum : ''} ${pin(i)}`}>
                    {footer(c)}
                  </Cell>
                );
              })}
            </tr>
          </tfoot>
        )}
      </table>
      {/* Полный текст обрезанной клетки — сетка показывает сама ([UI-52]), экрану ничего не нужно. */}
      <TruncatedTips table={table} />
    </div>
  );
}

/** Щелчок, которым закончили выделять текст в строке, — не «открыть строку». */
function selectingText(): boolean {
  return (window.getSelection()?.toString() ?? '') !== '';
}

/**
 * Отступы закреплённых колонок. Липкой клетке нужен отступ слева — сумма ширин колонок перед ней, а
 * ширины знает только браузер. Меряем шапку и кладём отступы переменными на саму таблицу: клетки
 * читают их из CSS, и перерисовывать сетку на каждое изменение ширины не приходится.
 */
function usePinOffsets(pinned: number, columnKeys: string) {
  const table = useRef<HTMLTableElement>(null);

  useLayoutEffect(() => {
    const element = table.current;
    if (!element || pinned <= 0) return;

    // По номеру колонки, а не по порядку в разметке: в двухэтажной шапке колонки без группы стоят в
    // первой строке, а с группой — во второй, и порядок в разметке с порядком колонок расходится.
    const heads = [...element.querySelectorAll<HTMLElement>('th[data-pin]')]
      .sort((a, b) => Number(a.dataset.pin) - Number(b.dataset.pin));
    const measure = () => {
      let left = 0;
      heads.forEach((th, i) => {
        element.style.setProperty(`--pin-${i}`, `${left}px`);
        left += th.offsetWidth;
      });
    };
    measure();

    const observer = new ResizeObserver(measure);
    heads.forEach(th => observer.observe(th));
    return () => observer.disconnect();
  }, [pinned, columnKeys]);

  return table;
}
