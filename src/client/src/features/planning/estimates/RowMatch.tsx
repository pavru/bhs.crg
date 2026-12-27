import { useEffect, useState } from 'react';
import { useCan } from '@/shared/api/access';
import {
  planRefusal, useUnitNames, useWorkTypeNames, type EstimateRevision, type EstimateRow, type PlanRefusal,
} from '@/shared/api/planningEstimates';
import {
  type ExactWorkMatchChoice, type RowMatchPreview, useMatchRow, useMatchRowPreview, useRefreshMatchRow,
} from '@/shared/api/planningMatches';
import { formatExactDecimal, formatQuantity } from '@/shared/format/format';
import { Banner } from '@/shared/ui/Banner';
import { Button } from '@/shared/ui/Button';
import { Checkbox } from '@/shared/ui/Checkbox';
import { ConfirmDialog } from '@/shared/ui/ConfirmDialog';
import { Modal, ModalExit, ModalNote, ModalPrimary } from '@/shared/ui/Modal';
import { useSnackbar } from '@/shared/ui/Snackbar';
import { StatusText } from '@/shared/ui/StatusText';
import { rowNumber } from './estimateRows';
import { memoryText } from './matchRows';
import { NewWorkTypeStep } from './NewWorkTypeStep';
import { RowAssignmentEditor } from './RowAssignmentEditor';
import { type AssignmentTableState, useWorkAssignmentTable } from './useWorkAssignmentTable';

export function RowMatch({ row, match, title, revision, seen, setVersion, busy, onClose }: {
  row: EstimateRow;
  match: ReturnType<typeof useMatchRow>;
  title: string;
  revision: EstimateRevision;
  seen: string;
  setVersion: (version: string | null) => void;
  busy: boolean;
  onClose: () => void;
}) {
  const toast = useSnackbar();
  const names = useWorkTypeNames();
  const state = useWorkAssignmentTable(row.sourceUnit, false, row, names.data?.records);
  const refresh = useRefreshMatchRow();
  const [remember, setRemember] = useState(true);
  const [refusal, setRefusal] = useState<PlanRefusal | null>(null);
  const [refreshing, setRefreshing] = useState(false);
  const [reviewSaved, setReviewSaved] = useState(false);
  const [previewCycle, setPreviewCycle] = useState(0);
  const [creating, setCreating] = useState(false);
  const [confirmClear, setConfirmClear] = useState(false);
  const [active, setActive] = useState(state.rows[0]?.key);
  const [focus, setFocus] = useState<number>();
  const [openEditor, setOpenEditor] = useState(false);
  const canCreate = useCan().permission('core.worktypes.edit') && !!state.types.data && !state.types.data.missing;
  const remembered = row.marks.find(mark => mark.code === 'remembered');
  const currentName = row.workTypeId ? names.data?.names.get(row.workTypeId) : null;
  const dirty = state.dirty || !remember;
  const needsRefresh = refusal?.kind === 'conflict' || refusal?.kind === 'gone';
  const draft = useDraftPreview(revision.id, row.id, seen, needsRefresh || refreshing ? null : state.exactChoice, previewCycle);
  const pendingRefusal = draft.error ? planRefusal(draft.error) : null;
  const missing = state.exactMissing ?? (draft.pending ? 'Проверяем итог сопоставления…' : null);

  function send(choice: ExactWorkMatchChoice | null, fingerprint?: string) {
    setRefusal(null);
    match.mutate({ lineId: row.id, version: seen, choice, remember, previewFingerprint: fingerprint }, {
      onSuccess: result => {
        setVersion(result.version);
        if (choice) toast.success(`Строка ${rowNumber(row)} — «${state.primary?.target?.name}»${memoryText(result.memory)}`);
        else toast.success(`Строка ${rowNumber(row)} снова ждёт сопоставления`);
        onClose();
      },
      onError: error => { setRefusal(planRefusal(error)); setVersion(null); },
    });
  }

  async function reread() {
    setOpenEditor(false);
    setRefreshing(true);
    try {
      await refresh();
      setVersion(null);
      setRefusal(null);
      if (needsRefresh || pendingRefusal?.kind === 'conflict') setReviewSaved(true);
      setPreviewCycle(value => value + 1);
    } catch (error) {
      setRefusal({ ...planRefusal(error), kind: 'conflict' });
    } finally {
      setRefreshing(false);
    }
  }

  function edit(key: number, moveFocus: boolean) {
    setActive(key);
    setOpenEditor(true);
    if (moveFocus) setFocus(key);
  }

  function changeDraft() {
    if (refusal && !needsRefresh) setRefusal(null);
  }

  function clear() {
    if (dirty) setConfirmClear(true);
    else send(null);
  }

  const source = row.sourceVolumeExact === undefined
    ? row.sourceVolume === null ? null : formatQuantity(row.sourceVolume)
    : row.sourceVolumeExact === null ? null : formatExactDecimal(row.sourceVolumeExact);
  const previewRefusal = refusal ?? pendingRefusal;
  const assignmentError = (draft.error as { response?: { data?: { workTypeId?: string; catalogChanged?: boolean } } } | null)
    ?.response?.data;
  const errorType = assignmentError?.workTypeId;
  const availableCatalog = state.types.data && !state.types.data.missing;
  const catalogNeedsRefresh = assignmentError?.catalogChanged || !!availableCatalog
    && state.rows.some(item => item.workTypeId && (!item.target || !item.unitId));
  const cannotSave = previewRefusal?.kind === 'conflict' || previewRefusal?.kind === 'gone';
  const notice = previewRefusal?.text ?? (catalogNeedsRefresh ? 'Проверьте доступность выбранного вида и его единицы.' : null);
  const retryPreview = cannotSave || catalogNeedsRefresh ? reread : draft.retry;
  const clearLabel = remembered ? 'Отменить подстановку' : 'Снять сопоставление';

  return <Modal open onOpenChange={open => { if (!open) onClose(); }} title={title} wide busy={busy} isDirty={dirty}
    footer={<>
      {missing && <ModalNote>{missing}</ModalNote>}
      <ModalExit />
      <ModalPrimary disabled={!draft.result || !state.exactChoice || needsRefresh || refreshing} loading={busy}
        onClick={() => { if (draft.result && state.exactChoice) send(state.exactChoice, draft.result.previewFingerprint); }}>
        Сопоставить
      </ModalPrimary>
    </>}>
    <div className="space-y-4">
      <section aria-label="Исходная позиция" className="min-w-0 space-y-1 rounded-md bg-surface-container px-3 py-2">
        <p className="break-words font-mono text-body-small text-on-surface-variant">{row.rateCode}</p>
        <p className="break-words text-body-medium">{row.name}</p>
        <p className="text-body-small tabular-nums text-on-surface-variant">
          {source ?? 'Исходный объём не указан'} {row.sourceUnit} · ред. {revision.number}
        </p>
        {(row.workTypeId || remembered) && <div className="flex flex-wrap items-center gap-2">
          {currentName && row.workTypeId !== state.primary?.workTypeId && <p className="min-w-0 break-words text-body-medium">
            Сохранённый основной вид · {currentName}
          </p>}
          {remembered && <StatusText tone="quiet" title={remembered.text}>Подставлено из шаблона</StatusText>}
          <Button multiline disabled={busy || refreshing || needsRefresh} onClick={clear}>{clearLabel}</Button>
        </div>}
      </section>
      <RowAssignmentEditor state={state} active={active} focus={focus} clearFocus={() => setFocus(undefined)}
        openEditor={openEditor} onBack={() => setOpenEditor(false)} busy={busy || refreshing}
        onSelect={edit} onAdd={() => { edit(state.add(), true); changeDraft(); }}
        onRemove={key => {
          const index = state.rows.findIndex(item => item.key === key);
          const next = state.rows[index + 1] ?? state.rows[index - 1];
          state.remove(key);
          setActive(next?.key);
          setOpenEditor(false);
          changeDraft();
          requestAnimationFrame(() => document.getElementById(next ? `row-assignment-${next.key}` : 'row-assignment-add')?.focus());
        }}
        onChange={changeDraft} result={draft.result} issue={errorType && pendingRefusal ? {
          workTypeId: errorType, text: pendingRefusal.text, catalogChanged: assignmentError?.catalogChanged === true,
        } : null}
        onRefreshCatalog={reread} onCreate={canCreate ? () => setCreating(true) : undefined} />
      {notice && (!errorType || catalogNeedsRefresh) && <Banner tone="error"
        actions={previewRefusal?.kind === 'forbidden' ? [] : [{
          label: cannotSave ? 'Перечитать и проверить'
            : catalogNeedsRefresh ? 'Перечитать справочник' : 'Повторить проверку',
          onClick: () => { if (refusal && !needsRefresh) setRefusal(null); void retryPreview(); },
          loading: refreshing,
        }]}>
        {notice}
      </Banner>}
      <div className={reviewSaved ? 'grid min-w-0 items-start gap-3 md:grid-cols-2' : undefined}>
        {reviewSaved && <SavedMatch row={row} names={names.data?.names} />}
        <MatchResult state={state} result={draft.result} pending={draft.pending || refreshing} />
      </div>
      <Checkbox checked={remember} onChange={setRemember}
        label={state.hasExplicit ? 'Запомнить состав — явные объёмы вводятся при следующем импорте'
          : row.rateCode ? `Запомнить для шифра «${row.rateCode}» — следующий импорт подставит сам` : 'Запомнить для шифра'} />
      {creating && <NewWorkTypeStep sourceUnit={row.sourceUnit} onBack={() => setCreating(false)}
        onCreated={made => { setCreating(false); edit(state.add(made), true); changeDraft(); }} />}
      <ConfirmDialog open={confirmClear} onOpenChange={setConfirmClear} title={`${clearLabel}?`}
        description="Сопоставление строки будет снято, введённые правки сброшены. Запомненный шаблон сохранится."
        confirmLabel={clearLabel} cancelLabel="Продолжить редактирование" onConfirm={() => send(null)} />
    </div>
  </Modal>;
}

function useDraftPreview(revision: string, line: string, version: string, choice: ExactWorkMatchChoice | null, cycle: number) {
  const request = choice === null ? null : JSON.stringify(choice);
  const [afterPause, setAfterPause] = useState(request);
  useEffect(() => {
    const timeout = setTimeout(() => setAfterPause(request), 220);
    return () => clearTimeout(timeout);
  }, [request]);
  const key = request === afterPause ? request : null;
  const query = useMatchRowPreview(revision, line, version, key, cycle);
  const result = key !== null && !query.isError && !query.isFetching && query.data?.version === version ? query.data : null;
  return {
    result, error: key !== null ? query.error : null, retry: query.refetch,
    pending: request !== null && (key === null || query.isFetching || query.isPending),
  };
}

function SavedMatch({ row, names }: { row: EstimateRow; names?: ReadonlyMap<string, string> }) {
  const assignments = row.assignments?.length ? row.assignments : row.workTypeId ? [{
    workTypeId: row.workTypeId, unitId: row.unitId, isPrimary: true,
    volume: row.volume, volumeExact: row.volumeExact, factor: row.factor, factorExact: row.factorExact,
    mode: row.factor === null ? 'explicit' : 'factor',
  }] : [];
  const units = useUnitNames(assignments.flatMap(item => item.unitId ? [item.unitId] : []));
  return <section aria-label="Сохранённое сопоставление" className="min-w-0 space-y-2 rounded-lg bg-surface-container p-3">
    <h2 className="text-title-medium">Сохранённое сопоставление</h2>
    <p className="text-body-small text-on-surface-variant">Сверьте сохранённые назначения с итогом вашего черновика.</p>
    {assignments.length === 0 ? <p className="text-body-medium">Строка не сопоставлена.</p> :
      <ul className="divide-y divide-outline-variant">
        {assignments.map(item => {
          const unit = item.unitId ? units.get(item.unitId) : null;
          const amount = shownMeasure(item.volumeExact, item.volume);
          const factor = shownMeasure(item.factorExact, item.factor);
          return <li key={item.workTypeId} className="space-y-0.5 py-2 text-body-medium">
            <p className="break-words">{names?.get(item.workTypeId) ?? 'Наименование вида недоступно'}
              {item.isPrimary && <span className="text-primary"> · основной</span>}</p>
            <p className="break-words tabular-nums">
              {amount === null ? 'Объём не указан' : amount}{unit && ` ${unit}`}
            </p>
            <p className="text-body-small text-on-surface-variant">
              {item.mode === 'explicit' ? 'Явное количество' : factor ? `Коэффициент ${factor}` : 'Пересчёт по коэффициенту'}
            </p>
          </li>;
        })}
      </ul>}
  </section>;
}
function shownMeasure(exact: string | null | undefined, previous: number | null): string | null {
  if (exact === null) return null;
  if (exact !== undefined) return formatExactDecimal(exact);
  return previous === null ? null : formatQuantity(previous);
}

function MatchResult({ state, result, pending }: {
  state: AssignmentTableState; result: RowMatchPreview | null; pending: boolean;
}) {
  return <section aria-label="Итог сопоставления" className="min-w-0 space-y-2 rounded-lg bg-surface-container-low p-3">
    <h2 className="text-title-medium">Итог сопоставления</h2>
    <p className="text-body-small text-on-surface-variant">Объёмы учитываются в плане, пока эта редакция действующая.</p>
    {pending && <p role="status" className="text-body-small">Проверяем итог…</p>}
    {state.rows.length === 0 && <p className="text-body-medium">Добавьте назначение.</p>}
    <ul className="divide-y divide-outline-variant">
      {state.rows.map(row => {
        const item = result?.assignments.find(assignment => assignment.workTypeId === row.workTypeId);
        return <li key={row.key} className="flex flex-wrap items-baseline justify-between gap-x-3 gap-y-1 py-2">
          <span className="min-w-0 flex-1 basis-52 break-words text-body-medium">
            {item?.workTypeName ?? row.target?.name ?? 'Вид не выбран'}
            {row.primary && <span className="text-primary"> · основной</span>}
            {item && <span className="block text-body-small text-on-surface-variant">
              {item.factor ? `Коэффициент ${formatExactDecimal(item.factor)} · ${state.sourceUnit ?? 'без единицы'} → ${item.unit}`
                : 'Явное количество'}
            </span>}
          </span>
          <span className="min-w-0 break-words text-body-medium tabular-nums">
            {item ? item.volume === null ? item.reason : `${formatExactDecimal(item.volume)} ${item.unit}`
              : row.exactMissing ?? 'Объём ожидает проверки'}
          </span>
        </li>;
      })}
    </ul>
  </section>;
}
