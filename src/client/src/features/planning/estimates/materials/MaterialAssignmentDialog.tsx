import { useId, useState } from 'react';
import { useCan } from '@/shared/api/access';
import { planRefusal, type PlanRefusal } from '@/shared/api/planningEstimates';
import {
  useMatchMaterialGroup, useMatchMaterialOccurrence, useMaterialOccurrences, usePlanNomenclature,
  useResourceCandidates, type MaterialGroup, type MaterialOccurrence, type MaterialOccurrences,
} from '@/shared/api/planningMatches';
import { formatCount } from '@/shared/format/format';
import { useDebouncedValue } from '@/shared/hooks/useDebouncedValue';
import { Button } from '@/shared/ui/Button';
import { Checkbox } from '@/shared/ui/Checkbox';
import { Modal, ModalAction, ModalExit, ModalPrimary } from '@/shared/ui/Modal';
import { SearchInput } from '@/shared/ui/SearchInput';
import { useSnackbar } from '@/shared/ui/Snackbar';
import { useKeyScroll } from '@/shared/ui/useKeyScroll';
import { apiError } from '@/shared/utils/apiError';
import { NewNomenclatureStep } from '@/features/costs/NewNomenclatureStep';
import { CandidatesStack, PickerOption } from '@/features/costs/PickerRows';
import { candidatesView } from '@/features/costs/candidatesView';
import { candidateRows, foundRows } from '@/features/costs/pickerCandidates';
import { usePickerSelection } from '@/features/costs/pickerSelection';
import { memoryText } from '../matchRows';
import { MaterialOccurrenceGrid, OccurrencePages } from './MaterialOccurrenceGrid';
import { materialTargetLabel } from './materialWorkspaceLabels';

export type AssignmentScope =
  | { kind: 'group' | 'unmatched'; snapshot: MaterialOccurrences }
  | { kind: 'occurrence'; item: MaterialOccurrence; snapshot: MaterialOccurrences };

interface Choice { id: string; name: string | null }

export function MaterialAssignmentDialog({ revisionId, group, scope, onClose }: {
  revisionId: string; group: MaterialGroup; scope: AssignmentScope; onClose: () => void;
}) {
  const toast = useSnackbar();
  const matchGroup = useMatchMaterialGroup(revisionId);
  const matchPoint = useMatchMaterialOccurrence(revisionId);
  const [picked, setPicked] = useState<Choice | null>(null);
  const [confirm, setConfirm] = useState(false);
  const [remember, setRemember] = useState(false);
  const [offset, setOffset] = useState(0);
  const [refusal, setRefusal] = useState<PlanRefusal | null>(null);
  const item = scope.kind === 'occurrence' ? scope.item : null;
  const snapshot = scope.snapshot;
  const page = useMaterialOccurrences(revisionId, group.key, offset, undefined, confirm && !item);
  const preview = page.data;
  const stale = preview !== undefined && preview.version !== snapshot.version;
  const pending = matchGroup.isPending || matchPoint.isPending;
  const targets = item ? [{ target: item.target, count: 1 }] : snapshot.targets.filter(entry =>
    scope.kind !== 'unmatched' || entry.target === null);
  const affected = targets.reduce((count, row) => count + row.count, 0);
  const replaced = targets.reduce((count, row) => count + (row.target && row.target.id !== picked?.id ? row.count : 0), 0);
  const eligible = !!picked && !pending && refusal?.kind !== 'conflict'
    && (item !== null || (!!preview && !page.isFetching && !page.isError && !stale));
  const scopeText = item
    ? `Только вхождение в строке № ${item.rowNumber ?? item.rowOrder}`
    : scope.kind === 'unmatched' ? 'Только вхождения без карточки во всей группе'
      : 'Вся группа, включая вхождения вне текущего фильтра';

  async function save() {
    if (!picked || !eligible) return;
    setRefusal(null);
    const request = { nomenclatureId: picked.id, version: snapshot.version, remember: group.canRemember && remember };
    try {
      if (item) {
        const result = await matchPoint.mutateAsync({ ...request, id: item.id });
        const count = item.target?.id === picked.id ? 0 : 1;
        toast.success(`Изменено вхождений: ${formatCount(count)}${memoryText(result.memory)}`);
      } else {
        const result = await matchGroup.mutateAsync({ ...request, key: group.key, onlyUnmatched: scope.kind === 'unmatched' });
        toast.success(`Изменено вхождений: ${formatCount(result.matched)}${memoryText(result.memory)}`);
      }
      onClose();
    } catch (error) {
      setRefusal(planRefusal(error));
    }
  }

  return <Modal open onOpenChange={open => { if (!open) onClose(); }}
    title={confirm ? 'Подтвердить привязку материала' : 'Выбрать карточку номенклатуры'} wide busy={pending}
    isDirty={remember || picked !== null}
    footer={<>
      <ModalExit />
      {confirm ? <>
        <ModalAction disabled={pending || stale || refusal?.kind === 'conflict'}
          onClick={() => { setRefusal(null); setConfirm(false); }}>К выбору карточки</ModalAction>
        <ModalPrimary disabled={!eligible} loading={pending} onClick={() => void save()}>Применить</ModalPrimary>
      </> : <ModalPrimary disabled={!picked} onClick={() => { setOffset(0); setConfirm(true); }}>Проверить изменения</ModalPrimary>}
    </>}>
    <div className="space-y-4">
      <div>
        <p className="text-title-small text-on-surface">{group.sourceName || 'Материал без наименования'}</p>
        <p className="text-body-medium text-on-surface-variant">{scopeText}</p>
      </div>
      {!confirm ? <NomenclatureChoices revisionId={revisionId} resourceId={item?.id ?? group.resourceId} group={group}
        current={picked?.id ?? null} onPick={setPicked} /> : <>
        <p className="text-body-medium">Новая карточка: <strong>{picked?.name ?? 'Без названия'}</strong></p>
        <p className="text-body-medium">
          В охвате {formatCount(affected)} вх. · действующих связей к замене: {formatCount(replaced)}
        </p>
        <ul className="space-y-1 text-body-medium text-on-surface-variant" aria-label="Текущие привязки в охвате">
          {targets.map(({ target, count }) => <li key={target?.id ?? 'unmatched'}>
            {materialTargetLabel(target)} · {formatCount(count)} вх.
          </li>)}
        </ul>
        {group.canRemember && <Checkbox checked={remember} onChange={setRemember}
          label="Запомнить эту карточку для будущих импортов по наименованию и единице" />}
        {(stale || refusal?.kind === 'conflict') && <p role="alert" className="text-body-medium text-error">
          {refusal?.text ?? 'Редакция изменилась после просмотра. Откройте правку заново и проверьте текущие связи.'}
        </p>}
        {refusal && refusal.kind !== 'conflict' && <p role="alert" className="text-body-medium text-error">{refusal.text}</p>}
        {!item && !stale && <>
          {page.isPending && <p className="text-body-medium text-on-surface-variant">Проверяем охват…</p>}
          {page.isError && <p role="alert" className="text-body-medium text-error">{apiError(page.error, 'Охват не прочитался')}</p>}
          {preview && <section aria-label="Вхождения перед изменением" className="space-y-2">
            {scope.kind === 'unmatched' && <p className="text-body-small text-on-surface-variant">
              В списке видны все вхождения. Связи у строк с карточкой сохранятся.
            </p>}
            <MaterialOccurrenceGrid page={preview} />
            <OccurrencePages page={preview} offset={offset} onChange={setOffset} busy={page.isFetching || pending} />
          </section>}
        </>}
      </>}
    </div>
  </Modal>;
}

function NomenclatureChoices({ revisionId, resourceId, group, current, onPick }: {
  revisionId: string; resourceId: string; group: MaterialGroup;
  current: string | null; onPick: (choice: Choice) => void;
}) {
  const [text, setText] = useState('');
  const [creating, setCreating] = useState(false);
  const term = useDebouncedValue(text.trim(), 250);
  const canCreate = useCan().permission('core.nomenclature.edit');
  const candidates = useResourceCandidates(revisionId, resourceId);
  const found = usePlanNomenclature(term);
  const similar = candidateRows(candidates.data, [], null);
  const searching = text.trim() !== '';
  const answer = searching && term === text.trim() && !found.isPlaceholderData ? found.data : undefined;
  const list = searching ? (answer ? foundRows(answer.items, similar.rows) : []) : similar.rows;
  const selection = usePickerSelection(list.map(row => row.id), current);
  const id = useId();
  const activeId = selection.index >= 0 ? `${id}-${selection.active}` : undefined;
  const byKeys = useKeyScroll(activeId);
  if (creating) return <NewNomenclatureStep from={{ name: group.sourceName, code: group.sourceCode, unit: group.sourceUnit }}
    plate={<p className="text-body-medium">{group.sourceName}</p>} narrow onBack={() => setCreating(false)}
    onPick={(choiceId, name) => { setCreating(false); onPick({ id: choiceId, name }); }} />;

  function choose(choice: Choice) {
    selection.select(choice.id);
    onPick(choice);
  }

  const options = <div id={id} role="listbox" aria-label="Карточки номенклатуры" onMouseLeave={selection.leave}>
    {list.map(row => <PickerOption key={row.id} id={`${id}-${row.id}`} row={row}
      active={row.id === selection.active} current={row.id === current} enter={row.id === selection.active} narrow={false} kinds={false}
      onChoose={choose} onHover={selection.hover} />)}
  </div>;
  return <div className="space-y-3">
    <SearchInput value={text} onChange={setText} placeholder="Поиск по номенклатуре" ariaLabel="Поиск по номенклатуре"
      combobox={{ listId: list.length ? id : undefined, activeId, onKeyDown: event => {
        if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
          event.preventDefault();
          byKeys();
          selection.step(event.key === 'ArrowDown' ? 1 : -1);
        }
        if (event.key === 'Enter' && selection.index >= 0) {
          event.preventDefault();
          choose(list[selection.index]);
        }
      } }} />
    {searching ? <>
      {found.isError ? <p role="alert" className="text-body-medium text-error">{apiError(found.error, 'Номенклатура не прочиталась')}</p>
        : !answer ? <p className="text-body-medium text-on-surface-variant">Ищем карточки…</p>
        : list.length === 0 ? <p className="text-body-medium text-on-surface-variant">Карточки не найдены</p> : options}
      {answer?.more && <p className="text-body-small text-on-surface-variant">Есть другие результаты. Уточните запрос.</p>}
      {!!answer?.inArchive && <p className="text-body-small text-on-surface-variant">В архиве по этому запросу: {formatCount(answer.inArchive)}</p>}
    </> : <CandidatesStack answer={candidates}
      view={candidatesView({ asked: true, answer: candidates, rows: list.length, more: similar.more, current: null })}
      headingId={`${id}-heading`}>
      {list.length > 0 && options}
    </CandidatesStack>}
    {canCreate && <Button variant="outlined" onClick={() => setCreating(true)}>Новая позиция…</Button>}
  </div>;
}
