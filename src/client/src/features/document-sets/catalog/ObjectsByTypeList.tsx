import { Icon } from '@/shared/ui/Icon';
import { Archive, Delete, Description, LinkIcon, Unarchive } from '@/shared/ui/icons';
import { IconButton } from '@/shared/ui/Button';
import { ArchivedMark } from '@/shared/ui/ArchivedMark';
import { ARCHIVED_WORD } from '@/shared/ui/archive';
import type { CommonDataEntry } from '@/shared/api/types';
import { Tooltip } from '@/shared/ui/Tooltip';

// Общие презентационные части списка «объекты по типу» (issue #88) — устраняют дублирование между
// системным каталогом (SystemCommonDataPage) и скоуп-панелью каталога (ScopedCatalogPanel). Обёртки
// групп (карточка-страница vs рейл-панель) намеренно разные (issue #8, три канала иерархии) и остаются
// на стороне страниц; здесь — группировка, строка объекта и метка роли/прокси.

/** Метка роли/прокси (issue #89): если запись ссылается (`_baseRef`) на объект ТОГО ЖЕ типа —
 *  показываем «→ реальный» и открываем его по клику. Цель ищется среди `resolvePool` (если задан —
 *  вся scope-цепочка, чтобы находить прокси-цель уровнем ВЫШЕ; иначе — `siblings` того же scope). */
export function ProxyRoleMarker({ entry, siblings, resolvePool, onOpen }: {
  entry: CommonDataEntry;
  siblings: CommonDataEntry[];
  /** Пул для резолва цели (обычно scope-цепочка `useCommonDataForScope`) — покрывает кросс-scope прокси. */
  resolvePool?: CommonDataEntry[];
  onOpen: (e: CommonDataEntry) => void;
}) {
  const br = (entry.data as Record<string, unknown>)?._baseRef;
  const tid = typeof br === 'string' ? br : (br && typeof br === 'object' && 'id' in br ? (br as { id?: string }).id : undefined);
  const target = tid ? (resolvePool ?? siblings).find(e => e.id === tid) : undefined;
  if (!target || target.compositeTypeId !== entry.compositeTypeId) return null;
  return (
    <Tooltip content="Открыть реальный объект">
      <button type="button" onClick={e => { e.stopPropagation(); onOpen(target); }}
        className="flex items-center gap-1 text-label-small text-on-surface-variant hover:text-primary shrink-0 max-w-[180px] truncate transition-colors">
        <Icon icon={LinkIcon} size={18} className="shrink-0" />→ {target.displayName}{target.archived && ` · ${ARCHIVED_WORD}`}
      </button>
    </Tooltip>
  );
}

/** Строка объекта: имя + метка роли + (превью полей / бейдж внеш.документа) + скрытые hover-действия.
 *  <paramref name="dense"/> — компактный вид (панель) vs просторный (страница). Разделитель/фон —
 *  через <paramref name="className"/> на стороне вызывающего. */
export function ObjectRow({
  entry, siblings, resolvePool, onEdit, onDelete, deleteDisabled = false, onArchive, archiveDisabled = false,
  dense = false, showPreview = false, docKind = false, readOnly = false, className = '',
}: {
  entry: CommonDataEntry;
  siblings: CommonDataEntry[];
  /** Пул для резолва прокси-цели (scope-цепочка) — покрывает кросс-scope прокси; см. ProxyRoleMarker. */
  resolvePool?: CommonDataEntry[];
  onEdit: (e: CommonDataEntry) => void;
  /** Не задан — удалять запись человеку нечем (нет права на её справочник): кнопки нет. */
  onDelete?: (e: CommonDataEntry) => void;
  deleteDisabled?: boolean;
  /**
   * «В архив» у действующей записи, «Вернуть из архива» у архивной (issue #1185). Не задано — кнопки
   * нет вовсе: у смотрящего нет права либо запись ведёт модуль.
   */
  onArchive?: (e: CommonDataEntry) => void;
  archiveDisabled?: boolean;
  readOnly?: boolean;
  dense?: boolean;
  showPreview?: boolean;
  docKind?: boolean;   // тип-документ во внешнем каталоге — иконка + бейдж (в плотном виде панели)
  className?: string;
}) {
  // Превью строки: только собственные скалярные поля. Исключаем служебные ключи (`_baseRef` и пр.,
  // с префиксом `_`) — иначе в UI протекал сырой uuid; и составные/массивные значения (объекты) —
  // иначе рендерился `[object Object]` (их содержимое смотрят в редакторе записи).
  const preview = Object.entries(entry.data)
    .filter(([k, v]) => !k.startsWith('_') && v != null && v !== '' && typeof v !== 'object')
    .slice(0, 3).map(([k, v]) => `${k}: ${v}`).join(' · ');
  // Вся строка кликабельна → редактирование (карандаш убран, консистентно со строками документов).
  // role="button"+tabIndex — доступно с клавиатуры; div (не <button>), чтобы вложенные кнопки
  // (метка прокси, удаление) были валидны. Вложенные интерактивы делают stopPropagation.
  return (
    <div
      role="button" tabIndex={0}
      onClick={() => onEdit(entry)}
      onKeyDown={e => {
        if (e.target === e.currentTarget && (e.key === 'Enter' || e.key === ' ')) {
          e.preventDefault();
          onEdit(entry);
        }
      }}
      aria-label={`${readOnly ? 'Просмотреть' : 'Редактировать'} «${entry.displayName}»`}
      className={`state-layer group flex items-center cursor-pointer outline-none focus-visible:ring-2 focus-visible:ring-primary focus-visible:ring-inset ${dense ? 'gap-3 px-3 py-2' : 'gap-4 px-4 py-3'} ${className}`}>
      {docKind && dense && <Icon icon={Description} size={18} className="text-warning shrink-0" />}
      {/* Архивная: имя приглушено, но не зачёркнуто — запись цела, её только нет в выборе. */}
      <span className={`flex-1 min-w-[8rem] flex items-center gap-2 text-body-medium ${entry.archived ? 'text-on-surface-variant' : 'text-on-surface'} ${dense ? '' : 'font-medium'}`}>
        <span className="truncate">{entry.displayName}</span>
        {entry.archived && <ArchivedMark className="font-normal" />}
      </span>
      <ProxyRoleMarker entry={entry} siblings={siblings} resolvePool={resolvePool} onOpen={onEdit} />
      {docKind && dense && (
        <span className="text-body-small px-1.5 py-0.5 rounded-xs bg-warning-container text-on-warning-container font-medium shrink-0">внеш. документ</span>
      )}
      {showPreview && preview && (
        <span className="text-body-small text-on-surface-variant truncate max-w-xs hidden sm:block">{preview}</span>
      )}
      <div className="flex items-center gap-1 opacity-0 group-hover:opacity-100 group-focus-within:opacity-100 transition-opacity shrink-0">
        <ObjectRowActions entry={entry} onArchive={onArchive} archiveDisabled={archiveDisabled}
          onDelete={onDelete} deleteDisabled={deleteDisabled} />
      </div>
    </div>
  );
}

export function ObjectRowActions({ entry, onDelete, deleteDisabled, onArchive, archiveDisabled }: {
  entry: CommonDataEntry; onDelete?: (entry: CommonDataEntry) => void; deleteDisabled: boolean;
  onArchive?: (entry: CommonDataEntry) => void; archiveDisabled: boolean;
}) {
  return <>
    {onArchive && (
      <IconButton label={entry.archived ? 'Вернуть из архива' : 'В архив'}
        onClick={e => { e.stopPropagation(); onArchive(entry); }}
        disabled={archiveDisabled} icon={entry.archived ? Unarchive : Archive} />
    )}
    {onDelete && (
      <IconButton label="Удалить" danger
        onClick={e => { e.stopPropagation(); onDelete(entry); }} disabled={deleteDisabled} icon={Delete} />
    )}
  </>;
}
