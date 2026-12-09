import { useContext, type ReactNode } from 'react';
import { ListDetailViewContext as ViewContext, useListDetailView, type ListDetailView } from './listDetailView';
import { Icon } from './Icon';
import { ArrowBack, ChevronRight } from './icons';
import type { IconDef } from './icons/types';
import { ListItem } from './ListItem';
import { Button } from './Button';
import { PageHeader, type PageHeaderProps } from './PageHeader';
import { SearchInput } from './SearchInput';
import { CountText } from './CountText';
import { StatusText } from './StatusText';
import { useCoversPrimaryFab } from './primaryFabContext';


/** Свой порядок сплита начинает с карточки — страницы уровня (см. ниже). Постоянная «запись»:
 *  она названа с первого кадра и не меняется, поэтому карточку показывает только `NavItem`. */
const OWN_START = 'own';

/** Ширины колонки на просторе. Классом целиком: Tailwind не соберёт имя, склеенное из частей. */
const NAV_WIDE: Record<string, string> = { 'w-80': '@2xl/ld:w-80', 'w-64': '@2xl/ld:w-64' };

/**
 * Тонкий layout-примитив «list-detail со вторичной навигацией» (issue #210, разбор с Архитектором+
 * Дизайнером). Владеет ТОЛЬКО рамками (шапка страницы, колонка навигации фикс. ширины 320px, область
 * detail) и Save-кластером в шапке detail. Модель навигации (табы/группы/список) и содержимое detail —
 * per-page слоты; реестр агрегации dirty — отдельный модуль (features/settings/typeEditorRegistry).
 * НЕ клиент этого shell: редактор документа (#192) — там навигация ВНУТРИ сущности + preview-панель.
 *
 * Тесно — уже 672 px САМОГО сплита (container query, как у `PageHeader`), а не окна: на ноутбуке с
 * развёрнутой панелью сплит тоже бывает тесным. Тогда колонка и карточка идут по очереди, у карточки
 * — кнопка «назад к списку» (issue #1355). Без `view` от страницы сплит ведёт очередь сам: начинает
 * с карточки, а к ней возвращает пункт `NavItem` — так устроены страницы уровня (стройка, раздел,
 * комплект), где колонка — разделы уровня, а не список записей.
 */
export function ListDetailShell({ overlay, nav, navWidth = 'w-80', detail, view, backLabel, navHidden = false, bare = false, embedded = false, ...header }:
  Omit<PageHeaderProps, 'title'> & {
  /** Строкой, а не узлом: им же названа колонка навигации для диктора. Остальные слоты шапки —
   *  те же, что у `PageHeader` (значок уровня, готовность по плану в `badge` — #796, крошки). */
  title: string;
  /** Полноэкранное состояние вместо сплита (загрузка / пустая коллекция). */
  overlay?: ReactNode;
  /** Содержимое левой колонки (табы/поиск/список) — per-page. Рамку/ширину задаёт shell. */
  nav: ReactNode;
  /** Ширина левой колонки (Tailwind-класс): по умолчанию w-80 (320px); w-64 (260) для вырожденных. */
  navWidth?: 'w-80' | 'w-64';
  /** Detail-панель или EmptyState «выберите …». */
  detail: ReactNode;
  /** Очередь «список / карточка» на узком месте — см. `useListDetailView`. */
  view?: ListDetailView;
  /** Подпись кнопки возврата к колонке на узком месте; по умолчанию — «К списку». */
  backLabel?: string;
  /**
   * Колонки нет и на просторе: место решила страница (экран счёта, D-10.3 costs-invoice-screen-10-layout),
   * и путь к списку — в карточке («‹ N из M ›»). Кнопки «К списку» тогда нет: путь назад уже есть.
   */
  navHidden?: boolean;
  /**
   * Шапки страницы нет на просторе (экран счёта при открытом счёте, D-10.8): её место отдано карточке, а
   * заголовок и действия страница ставит в колонку. Уже 672 px шапка остаётся — в ней меню раздела телефона.
   */
  bare?: boolean;
  /** Вложенный сплит: заголовок страницы и меню раздела уже рисует родительский экран. */
  embedded?: boolean;
}) {
  const own = useListDetailView(OWN_START);
  const current = view ?? own;
  const onDetail = current.view === 'detail';
  // На телефоне карточка занимает место списка — плавающая кнопка закрыла бы её поля (#1434).
  useCoversPrimaryFab(onDetail);
  return (
    <div className="h-full flex flex-col @container/ld">
      {!embedded && (bare ? <div className="@2xl/ld:hidden"><PageHeader bar {...header} /></div> : <PageHeader bar {...header} />)}
      {overlay ?? (
        <ViewContext.Provider value={current}>
          <div className="flex-1 min-h-0 flex">
            <nav aria-label={header.title} data-testid="ld-nav"
              // Под концом списка — место для плавающей кнопки, пока она есть (#1434, `--fab-clearance`).
              className={`w-full ${NAV_WIDE[navWidth]} shrink-0 @2xl/ld:border-r border-outline-variant flex flex-col bg-surface pb-[var(--fab-clearance,0px)] ${
                navHidden && onDetail ? 'hidden' : onDetail ? '@max-2xl/ld:hidden' : ''}`}>
              {nav}
            </nav>
            <div data-testid="ld-detail" className={`flex-1 min-w-0 min-h-0 flex flex-col ${onDetail ? '' : '@max-2xl/ld:hidden'}`}>
              {!navHidden && <button type="button" onClick={current.showList}
                className="@2xl/ld:hidden shrink-0 flex items-center gap-2 h-11 px-4 border-b border-outline-variant text-body-medium font-medium text-primary state-layer focus-ring-inset">
                <Icon icon={ArrowBack} size={18} className="shrink-0" />
                {backLabel ?? 'К списку'}
              </button>}
              {/* `*:min-w-0` — карточке, а не каждой странице: без него широкая таблица в карточке
                  растягивает её за экран (накладная на телефоне — 584 px при 375, #1557). Прокрутку
                  вбок берёт на себя рамка таблицы. */}
              <div className="flex-1 min-h-0 flex *:min-w-0">{detail}</div>
            </div>
          </div>
        </ViewContext.Provider>
      )}
    </div>
  );
}

/** Поле поиска в шапке левой колонки — единый вид (issue #210, инвариант Дизайнера). */
export function NavSearchInput({ value, onChange, placeholder = 'Поиск…' }: {
  value: string; onChange: (v: string) => void; placeholder?: string;
}) {
  return (
    <div className="p-3 shrink-0">
      <SearchInput value={value} onChange={onChange} placeholder={placeholder} />
    </div>
  );
}

/** Заголовок группы левой навигации («Комплекты», «Этот раздел», …) — подзаголовок списка MD3 ([UI-84]):
 *  `title-small` роли `on-surface-variant`, отступы 16 / 16 / 8. */
export function NavSection({ label }: { label: string }) {
  return <div className="px-4 pt-4 pb-2 text-title-small text-on-surface-variant">{label}</div>;
}

/**
 * Пункт левой навигации scope-страницы (issue #210, ось видимости) — строка `ListItem` ([UI-84], sharedui-md3-18).
 * Два рода (аффорданс кодирует scope): `chevron` — «ребёнок» (уводит вглубь/роут): счётчик перед chevron,
 * НИКОГДА не выбран; без `chevron` — ресурс/контент уровня (меняет detail на месте): число у подписи
 * (`CountText`), выбран при active.
 */
export function NavItem({ icon, label, count, active, chevron, filter, onClick, alert, alertDanger, progress, progressTitle, note }: {
  /** Знак 24 — символом: размер задаёт строка (Л5). */
  icon?: IconDef; label: string; count?: number; active?: boolean; chevron?: boolean; onClick: () => void;
  /** Пункт сужает СПИСОК (отбор по состоянию), а не меняет карточку: на узком месте он оставляет
   *  список на экране — показать карточку значило бы спрятать только что отобранное (issue #1355). */
  filter?: boolean;
  /** Готовность по плану, % (#796). null/пусто — плана нет, и рисовать нечего: «0 %» соврал бы.
   *  Тон НЕЙТРАЛЬНЫЙ: красный на этих экранах занят арифметикой сверки, и второй красный читался
   *  бы как ошибка там, где просто не всё готово. */
  progress?: number | null;
  /** Расшифровка процента для подсказки: сколько закрыто и сколько комплектов в счёт не вошли.
   *  В пилюле помещается только цифра, а цифра без оговорки «без плана: N» противоречит шапке
   *  уровня, где оговорка есть. */
  progressTitle?: string;
  /** Сколько проблем ждёт разбора ниже по иерархии. Ноль/пусто — маркер не рисуется: он существует,
   *  чтобы отличать «есть что разобрать» от «пусто», а нарисованный ноль этой задачи не решает. */
  alert?: number;
  /** Расхождение, посчитанное СИСТЕМОЙ. Красный зарезервирован за арифметикой: двести утверждений
   *  агента — не то же самое, что одно расхождение в числах. */
  alertDanger?: boolean;
  /** Пометка на месте счётчика: панель открыта по ссылке вне пространства (plan-02, макет П0). */
  note?: string;
}) {
  // Ребёнок с шевроном выбранным не бывает — ни заливкой, ни `aria-current`.
  const selected = !!active && !chevron;
  // Пункт уровня меняет карточку на месте — на узком месте её и надо показать (issue #1355).
  // Ребёнок уводит на другой адрес, отбор меняет список: им карточка ни при чём.
  const view = useContext(ViewContext);
  return (
    <ListItem icon={icon} headline={label} selected={selected}
      onClick={() => { if (!chevron && !filter) view?.showDetail(); onClick(); }}
      trailing={<>
        {progress != null && (
          <StatusText tone={progress === 100 ? 'success' : 'neutral'} title={progressTitle ?? `Готовность по плану: ${progress}%`} className="tabular-nums">
            {progress}%
          </StatusText>
        )}
        {alert != null && alert > 0 && (
          // Пометка с числом, а не badge: у badge один цвет — красный, а красный здесь зарезервирован за
          // арифметикой (`alertDanger`); знак тона различает «разобрать» и «расхождение» и без цвета.
          <StatusText tone={alertDanger ? 'error' : 'warning'} title={`Требует разбора: ${alert}`} className="tabular-nums">
            {alert > 99 ? '99+' : alert}
          </StatusText>
        )}
        {chevron ? (
          <>
            {count != null && <CountText>{count}</CountText>}
            <Icon icon={ChevronRight} size={24} className="shrink-0 text-on-surface-variant" />
          </>
        ) : note ? (
          <StatusText>{note}</StatusText>
        ) : (
          count != null && count > 0 && (
            <CountText onContainer={selected && 'secondary'}>{count}</CountText>
          )
        )}
      </>} />
  );
}

/** Имя выбранного объекта в `DetailHeader` (issue #1352): `h2` — на ступень ниже заголовка страницы,
 *  крупно, но тише его (`title-large`, вес 400). Длинное переносится на вторую строку, а не режется сразу:
 *  на телефоне подсказки по наведению нет, и обрезанное имя было бы не дочитать. Длиннее двух строк —
 *  многоточие, полностью — в подсказке. */
export function DetailTitle({ children }: { children: string }) {
  return <h2 className="text-title-large text-on-surface line-clamp-2 break-words min-w-0" title={children}>{children}</h2>;
}

/** Sticky-шапка detail: слева доменный `heading` (имя+бейджи+код), справа dirty-бейдж + «Сохранить»
 *  (единственный общий концерн) + доменные `actions` (group-picker/delete). Инвариант: «Сохранить»
 *  ТОЛЬКО здесь. */
export function DetailHeader({ heading, dirty, saving, onSaveAll, onRevert, actions }: {
  heading: ReactNode;
  dirty: boolean; saving: boolean; onSaveAll?: () => Promise<void>;
  /** Откат несохранённых правок; если задан — показывается кнопка «Отмена» (активна при dirty). */
  onRevert?: () => void;
  actions?: ReactNode;
}) {
  return (
    <div className="shrink-0 px-6 py-4 border-b border-outline-variant bg-surface">
      <div className="flex items-start gap-3">
        <div className="min-w-0 flex-1">{heading}</div>
        <div className="flex items-center gap-1.5 shrink-0">
          {dirty && <span className="text-body-small px-2 py-0.5 rounded-full font-medium bg-warning-container text-on-warning-container">есть изменения</span>}
          {onRevert && (
            <Button variant="text" disabled={!dirty || saving} onClick={onRevert}>Отмена</Button>
          )}
          {onSaveAll && <Button variant="filled" disabled={!dirty} loading={saving}
            onClick={() => { onSaveAll().catch(() => { /* ошибки показаны в формах */ }); }}>
            Сохранить
          </Button>}
          {actions}
        </div>
      </div>
    </div>
  );
}
