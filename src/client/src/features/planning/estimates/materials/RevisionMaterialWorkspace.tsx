import { useState } from 'react';
import type { EstimateRevision } from '@/shared/api/planningEstimates';
import {
  useMaterialOccurrences, useRevisionMaterials, type MaterialGroup, type MaterialOccurrence, type MaterialSource,
} from '@/shared/api/planningMatches';
import { formatCount, formatQuantity } from '@/shared/format/format';
import { Button } from '@/shared/ui/Button';
import { EmptyState } from '@/shared/ui/EmptyState';
import { Icon } from '@/shared/ui/Icon';
import { Inventory } from '@/shared/ui/icons';
import { ListDetailShell, NavSearchInput } from '@/shared/ui/ListDetailShell';
import { ListItem } from '@/shared/ui/ListItem';
import { Modal, ModalExit } from '@/shared/ui/Modal';
import { Select, SelectItem } from '@/shared/ui/Select';
import { StatusText } from '@/shared/ui/StatusText';
import { useListDetailView } from '@/shared/ui/listDetailView';
import { apiError } from '@/shared/utils/apiError';
import { useEstimateEdit } from '../useEstimateEdit';
import { MaterialAssignmentDialog, type AssignmentScope } from './MaterialAssignmentDialog';
import { sourceLabel } from './materialWorkspaceLabels';
import { MaterialOccurrenceGrid, OccurrencePages } from './MaterialOccurrenceGrid';

const statusLabel = { unmatched: 'Без привязки', partial: 'Частично сопоставлено', matched: 'Сопоставлено', mixed: 'Конфликт' };
type Status = keyof typeof statusLabel;
type StatusFilter = Status | '';
type SourceFilter = MaterialSource | '';

function partiallyMatched(group: MaterialGroup): boolean {
  return group.unmatchedOccurrences > 0
    && group.unmatchedOccurrences < group.standaloneOccurrences + group.embeddedOccurrences;
}

function groupStatus(group: MaterialGroup): Status {
  if (group.marks.some(mark => mark.code === 'mixed')) return 'mixed';
  if (!group.unmatchedOccurrences) return 'matched';
  return partiallyMatched(group) ? 'partial' : 'unmatched';
}

function matchesStatus(group: MaterialGroup, status: StatusFilter): boolean {
  if (!status) return true;
  return status === 'partial' ? partiallyMatched(group) : groupStatus(group) === status;
}

function GroupStatus({ group }: { group: MaterialGroup }) {
  const status = groupStatus(group);
  const tone = status === 'matched' ? 'success' : status === 'mixed' || status === 'partial' ? 'warning' : 'neutral';
  return <>
    <StatusText tone={tone}>{statusLabel[status]}</StatusText>
    {status === 'mixed' && partiallyMatched(group) && (
      <StatusText tone="warning">Без привязки: {formatCount(group.unmatchedOccurrences)}</StatusText>
    )}
  </>;
}

export function RevisionMaterialWorkspace({ revision, onClose, onRow }: {
  revision: EstimateRevision; onClose: () => void; onRow: (item: MaterialOccurrence) => void;
}) {
  const materials = useRevisionMaterials(revision.id);
  const view = useListDetailView();
  const editable = useEstimateEdit();
  const [query, setQuery] = useState('');
  const [status, setStatus] = useState<StatusFilter>('');
  const [source, setSource] = useState<SourceFilter>('');
  const [selected, setSelected] = useState<string>();
  const term = query.trim().toLocaleLowerCase('ru');
  const groups = (materials.data ?? []).filter(group =>
    matchesStatus(group, status)
    && (!source || (source === 'embedded' ? group.embeddedOccurrences : group.standaloneOccurrences) > 0)
    && [group.sourceName, ...group.justifications].some(value => value.toLocaleLowerCase('ru').includes(term)));
  const focused = groups.find(group => group.key === selected) ?? groups[0];

  return <Modal open onOpenChange={open => { if (!open) onClose(); }} title={`Материалы редакции № ${revision.number}`}
    fullScreen flushBody nothingToLose footer={<ModalExit>Закрыть</ModalExit>}>
    <ListDetailShell title="Группы материалов" bare view={view} backLabel="К материалам"
      nav={<>
        <NavSearchInput value={query} onChange={setQuery} placeholder="Материал или обоснование" />
        <div className="flex shrink-0 flex-wrap gap-2 px-3 pb-3">
          <Select variant="chip" aria-label="Состояние привязки" emptyItem="Все состояния"
            value={status} onValueChange={value => setStatus(value as StatusFilter)}>
            {Object.entries(statusLabel).map(([key, label]) => <SelectItem value={key} key={key}>{label}</SelectItem>)}
          </Select>
          <Select variant="chip" aria-label="Источник" emptyItem="Все источники"
            value={source} onValueChange={value => setSource(value as SourceFilter)}>
            {Object.entries(sourceLabel).map(([key, label]) => <SelectItem value={key} key={key}>{label}</SelectItem>)}
          </Select>
        </div>
        <div className="min-h-0 flex-1 overflow-y-auto" aria-label="Материалы редакции">
          {materials.isPending && <p className="px-4 py-2 text-body-medium text-on-surface-variant">Читаем материалы…</p>}
          {materials.isError && <p role="alert" className="px-4 py-2 text-body-medium text-error">
            {apiError(materials.error, 'Материалы редакции не прочитались')}
          </p>}
          {materials.isSuccess && groups.length === 0 && <p className="px-4 py-2 text-body-medium text-on-surface-variant">
            {materials.data.length ? 'По этому отбору материалов нет' : 'В редакции нет материалов'}
          </p>}
          {groups.map(group => <ListItem key={group.key} headline={group.sourceName || 'Без наименования'}
            selected={group.key === focused?.key}
            supporting={<>{formatQuantity(group.quantity)} {group.sourceUnit ?? 'без единицы'}
              {' · '}{formatCount(group.standaloneOccurrences + group.embeddedOccurrences)} вх.</>}
            trailing={<GroupStatus group={group} />}
            onClick={() => { setSelected(group.key); view.showDetail(); }} />)}
        </div>
      </>}
      detail={focused ? <MaterialGroupDetail key={`${focused.key}:${source}`} revision={revision}
        group={focused} source={source || undefined} editable={editable} onRow={onRow} />
        : <div className="w-full p-4"><EmptyState icon={<Icon icon={Inventory} size={24} aria-hidden />} title="Нет выбранного материала" /></div>} />
  </Modal>;
}

function MaterialGroupDetail({ revision, group, source, editable, onRow }: {
  revision: EstimateRevision; group: MaterialGroup; source?: MaterialSource;
  editable: boolean; onRow: (item: MaterialOccurrence) => void;
}) {
  const [offset, setOffset] = useState(0);
  const [edit, setEdit] = useState<AssignmentScope>();
  const page = useMaterialOccurrences(revision.id, group.key, offset, source);
  const data = page.data;
  const frozen = data?.frozen ?? (revision.frozen !== null);
  const canEdit = editable && data !== undefined && !page.isFetching && !page.isError;
  const unmatched = data?.targets.find(entry => entry.target === null)?.count ?? 0;
  const groupAction = canEdit && (!frozen || unmatched > 0);

  return <section className="flex-1 space-y-4 overflow-auto p-4" aria-label="Вхождения материала">
    <div className="flex flex-wrap items-start justify-between gap-2">
      <div className="space-y-1">
        <h2 className="text-title-medium text-on-surface">{group.sourceName || 'Без наименования'}</h2>
        <p className="text-body-medium text-on-surface-variant">
          {formatQuantity(group.quantity)} {group.sourceUnit ?? 'без единицы'} · {formatCount(group.rows)} строк
        </p>
        <GroupStatus group={group} />
      </div>
      {groupAction && (
        <Button variant="filled" onClick={() => setEdit({ kind: frozen ? 'unmatched' : 'group', snapshot: data })}>
          {frozen ? 'Привязать несопоставленные' : 'Изменить группу'}
        </Button>
      )}
    </div>
    {frozen && <p className="text-body-medium text-on-surface-variant">
      Редакция зафиксирована. Можно привязать вхождения, у которых ещё нет карточки.
    </p>}
    {page.isPending && <p className="text-body-medium text-on-surface-variant">Читаем вхождения…</p>}
    {page.isError && <div role="alert" className="space-y-2 text-body-medium text-error">
      <p>{apiError(page.error, 'Вхождения не прочитались')}</p>
      <Button variant="outlined" onClick={() => void page.refetch()}>Повторить</Button>
    </div>}
    {data && <>
      {source && <p className="text-body-small text-on-surface-variant">
        {sourceLabel[source]} · {formatCount(data.total)} из {formatCount(data.groupTotal)} вх.
      </p>}
      <MaterialOccurrenceGrid page={data} onRow={onRow}
        onEdit={canEdit ? item => setEdit({ kind: 'occurrence', item, snapshot: data }) : undefined} />
      <OccurrencePages page={data} offset={offset} onChange={setOffset} busy={page.isFetching} />
    </>}
    {edit && <MaterialAssignmentDialog revisionId={revision.id} group={group} scope={edit} onClose={() => setEdit(undefined)} />}
  </section>;
}
