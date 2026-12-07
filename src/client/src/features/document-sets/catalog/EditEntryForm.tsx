import { useCommonDataEntry } from '@/shared/api/commonData';
import type { CommonDataEntry, CatalogScope, DocumentType } from '@/shared/api/types';
import { ArchivedRefsProvider } from '../fields';
import { NomenclatureMemberships } from '../../common-data/NomenclatureMemberships';
import { CatalogEntryForm } from './index';
import { ArchivedBanner } from './ArchiveParts';
/**
 * Редактирование записи — по ПОЛНОЙ записи из `/{id}`, а не по той, что пришла со списком
 * (issue #520). Списочный ответ отдаётся без тяжёлой полезной нагрузки картинок, а форма засевает
 * свои значения из `entry.data` и отправляет их обратно при сохранении: открой мы её на списочной
 * копии — сохранение стёрло бы печати и факсимиле.
 */
export function EditEntryForm({ id, onClose, employee, archiveBusy, onUnarchive, readBase, ...rest }: {
  id: string;
  /** Адрес чтения записи — у экрана своей двери свой (см. {@link useCommonDataEntry}). */
  readBase?: string;
  employee: boolean;
  archiveBusy: boolean;
  onUnarchive?: (e: CommonDataEntry) => void;
  compositeTypes: DocumentType[];
  documentTypes: DocumentType[];
  allDocTypes: DocumentType[];
  scope: CatalogScope;
  scopeId: string | null;
  onClose: () => void;
}) {
  // Форма собирается только по ответу, пришедшему ПОСЛЕ открытия (ревью PR #1231): копия из кэша
  // живёт минуту и отдаётся сразу, а форма засевает из неё и значения, и версию. Собранная по
  // устаревшей копии, она показывала бы прежнее содержимое и на первое же сохранение получала
  // отказ «запись изменили» — хотя одновременной правки не было.
  const { data: entry, isLoading, isFetchedAfterMount } = useCommonDataEntry(id, true, readBase);
  if (isLoading || !entry || !isFetchedAfterMount) {
    return <div className="p-8 text-center text-body-medium text-on-surface-variant">Загрузка записи…</div>;
  }
  const systemGroups = rest.scope === 'System' && !readBase;
  const archived = entry.archived && <ArchivedBanner employee={employee} busy={archiveBusy}
    onReturn={onUnarchive && (() => onUnarchive(entry))} />;
  if (systemGroups && !rest.allDocTypes.some(type => type.id === entry.compositeTypeId)) {
    return <>
      <h2 className="px-6 pt-4 text-title-medium">{entry.displayName}</h2>
      {archived}
      <NomenclatureMemberships id={entry.id} name={entry.displayName} />
    </>;
  }
  // Архивную запись править можно; плашка объясняет состояние и даёт вернуть (issue #1185).
  return (
    <>
      {archived}
      {systemGroups && <NomenclatureMemberships id={entry.id} name={entry.displayName} />}
      {/* Пометки «в архиве» у плиток ссылок — по сохранённым данным записи (issue #1185). */}
      <ArchivedRefsProvider data={entry.data} ownerId={entry.id}>
        <CatalogEntryForm entry={entry} onClose={onClose} {...rest} />
      </ArchivedRefsProvider>
    </>
  );
}
