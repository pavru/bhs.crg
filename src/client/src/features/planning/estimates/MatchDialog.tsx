import { useState } from 'react';
import { Add } from '@/shared/ui/icons';
import { useCan } from '@/shared/api/access';
import {
  planRefusal, useWorkTypeNames, type EstimateRevision, type EstimateRow, type PlanRefusal, type RevisionSection,
} from '@/shared/api/planningEstimates';
import { useMatchLines, useMatchRow, type LinesMatchResult } from '@/shared/api/planningMatches';
import { Button } from '@/shared/ui/Button';
import { Checkbox } from '@/shared/ui/Checkbox';
import { Chip } from '@/shared/ui/Chip';
import { DataGrid, type DataGridColumn } from '@/shared/ui/DataGrid';
import { Modal, ModalAction, ModalButtons, ModalExit, ModalNote, ModalPrimary } from '@/shared/ui/Modal';
import { StatusText } from '@/shared/ui/StatusText';
import { useSnackbar } from '@/shared/ui/Snackbar';
import { formatCount, formatQuantity } from '@/shared/format/format';
import { ruPlural } from '@/shared/utils/pluralize';
import { memoryText, nextWaitingSection, planVolume, sectionRows, waiting, waitingUnits } from './matchRows';
import { NewWorkTypeStep } from './NewWorkTypeStep';
import { WorkAssignmentTable } from './WorkAssignmentTable';
import { useWorkAssignmentTable, type AssignmentTableState } from './useWorkAssignmentTable';
import { rowNumber } from './estimateRows';

/** Что сопоставляют: раздел ЛСР целиком либо одну строку. */
export type MatchTarget = { kind: 'section'; code: string | null } | { kind: 'row'; rowId: string };

/**
 * Окно сопоставления строк с видами работ (ТЗ PLAN-6.1, макет П1 1г): раздел ЛСР целиком одним действием,
 * исключения — построчно.
 *
 * - Раздел берёт одну единицу расценки — чипами сверху; строки других единиц остаются ждать и названы заранее.
 *   Ждущие строки выбранной единицы отмечены флажками; снятые тоже остаются ждать.
 * - «Сопоставить и к следующему» — следующий раздел, где ждут, в этом же окне (из варианта 3).
 * - «Запомнить» включено по умолчанию: неверно запомненное исправляют в списке запомненного (ответ П1).
 * - «Новый вид работы» — шагом окна и только при `core.worktypes.edit`: без права пункта нет в разметке. Нет его и
 *   при незаведённом классификаторе ([WORK-59]): заведение всё равно получило бы отказ.
 * - Отказ 409 — над кнопками словами сервера, набранное цело; следующая попытка — по перечитанной редакции.
 */
export function MatchDialog({ revision, rows, sections, target, onClose }: {
  revision: EstimateRevision;
  /** Все строки редакции — окно берёт из них раздел и следующий раздел. */
  rows: readonly EstimateRow[];
  sections: readonly RevisionSection[];
  target: MatchTarget;
  onClose: () => void;
}) {
  const [at, setAt] = useState(target);
  // Версия из ответа последней правки: перечитанная смета догнала бы её позже следующего нажатия. `null` — версия
  // редакции с экрана (после отказа 409 — перечитанная).
  const [version, setVersion] = useState<string | null>(null);
  const seen = version ?? revision.version;
  const matchRow = useMatchRow(revision.id);
  const matchLines = useMatchLines(revision.id);
  const busy = matchRow.isPending || matchLines.isPending;

  const row = at.kind === 'row' ? rows.find(r => r.id === at.rowId) ?? null : null;
  const title = at.kind === 'section'
    ? (at.code === null ? 'Сопоставить строки вне разделов' : `Сопоставить раздел ${at.code}`)
    : `Строка ${row ? rowNumber(row) : ''}: виды работ`;
  const common = { title, revision, seen, setVersion, busy, onClose };

  if (at.kind === 'section')
    return <SectionMatch key={at.code ?? ''} code={at.code} rows={rows} sections={sections} match={matchLines}
      onNext={code => setAt({ kind: 'section', code })} {...common} />;
  if (row) return <RowMatch key={row.id} row={row} match={matchRow} {...common} />;
  return <Modal open onOpenChange={open => { if (!open) onClose(); }} title={title} wide busy={busy}>
    <p role="alert" className="text-body-medium text-error">Строки больше нет в редакции — перечитайте смету.</p>
  </Modal>;
}

interface Common {
  title: string;
  revision: EstimateRevision;
  seen: string;
  setVersion: (v: string | null) => void;
  busy: boolean;
  onClose: () => void;
}

const rowsWord = (n: number) => `${formatCount(n)} ${ruPlural(n, 'строку', 'строки', 'строк')}`;

function SectionMatch({ code, rows, sections, match, onNext, title, revision, seen, setVersion, busy, onClose }: Common & {
  code: string | null;
  rows: readonly EstimateRow[];
  sections: readonly RevisionSection[];
  match: ReturnType<typeof useMatchLines>;
  onNext: (code: string | null) => void;
}) {
  const toast = useSnackbar();
  const inSection = sectionRows(rows, code);
  const units = waitingUnits(inSection);
  const [unit, setUnit] = useState<string | null | undefined>(undefined);
  const chosenUnit = unit === undefined ? units[0]?.unit ?? null : unit;
  const state = useWorkAssignmentTable(chosenUnit, true);
  // Снятые флажки — исключения; по умолчанию отмечены все ждущие строки выбранной единицы.
  const [off, setOff] = useState<ReadonlySet<string>>(new Set());
  const [remember, setRemember] = useState(true);
  const [refusal, setRefusal] = useState<PlanRefusal | null>(null);
  const [outcome, setOutcome] = useState<LinesMatchResult | null>(null);
  const [creating, setCreating] = useState(false);
  const canCreate = useCan().permission('core.worktypes.edit') && !state.types.data?.missing;

  const candidates = inSection.filter(r => waiting(r) && r.sourceUnit === chosenUnit);
  const picked = candidates.filter(r => !off.has(r.id));
  const section = sections.find(s => s.code === code);
  const next = nextWaitingSection(sections, rows, code);
  const matched = inSection.filter(r => r.kind === 'work' && r.workTypeId).length;
  const works = inSection.filter(r => r.kind === 'work').length;

  const submit = (then: 'close' | 'next') => {
    if (!state.choice || picked.length === 0) return;
    setRefusal(null);
    match.mutate({ lineIds: picked.map(r => r.id), version: seen, choice: state.choice, sourceUnit: chosenUnit, remember }, {
      onSuccess: done => {
        setVersion(done.version);
        if (done.matched > 0) state.markSaved();
        const skipped = done.skipped.length ? ` · пропущено: ${formatCount(done.skipped.length)} — ${done.skipped[0].text}` : '';
        toast.success(`Сопоставлено: ${rowsWord(done.matched)} — «${state.primary?.target?.name}»${memoryText(done.memory)}${skipped}`);
        if (done.skipped.length) setOutcome(done);
        else if (then === 'next' && next) onNext(next.code); else onClose();
      },
      onError: e => { setRefusal(planRefusal(e)); setVersion(null); },
    });
  };

  const ready = state.choice !== null && picked.length > 0;
  const hint = state.missing ?? (picked.length === 0 ? 'Отметьте строки, которые сопоставить.' : null);

  return <Modal open onOpenChange={open => { if (!open) onClose(); }} title={title} wide busy={busy} isDirty={state.dirty}>
    <div className="space-y-4">
      <p className="text-body-medium text-on-surface-variant">
        {section?.name ?? (code === null ? 'Строки вне разделов ЛСР' : '')} · ред. {revision.number} ·{' '}
        {formatCount(works)} {ruPlural(works, 'строка-работа', 'строки-работы', 'строк-работ')}, сопоставлено {formatCount(matched)} ·{' '}
        <b className="font-medium">ждут {formatCount(inSection.filter(waiting).length)}</b>
      </p>

      {units.length > 1 && (
        <div className="flex flex-wrap items-center gap-2">
          <span className="text-body-small text-on-surface-variant">В разделе:</span>
          {units.map(u => (
            <Chip key={u.unit ?? ''} selected={u.unit === chosenUnit} count={formatCount(u.rows)}
              // Набранный коэффициент — для прежней единицы: перенесённый на другую, он дал бы план во сто раз больше.
              onClick={() => { if (u.unit !== chosenUnit) { setUnit(u.unit); state.resetFactors(); setOutcome(null); } }}>
              {u.unit ?? 'без единицы'}
            </Chip>
          ))}
          <span className="text-body-small text-on-surface-variant">— раздел берёт одну единицу; строки других единиц останутся ждать</span>
        </div>
      )}

      <WorkAssignmentTable state={state} sourceVolume={picked[0]?.sourceVolume ?? null}
        sample={picked[0] ? rowNumber(picked[0]) : undefined} />

      {state.hasExplicit && <p className="text-body-medium text-on-surface-variant">
        Строки, которым нужен явный объём, будут пропущены. Заполните объём в каждой строке отдельно.
      </p>}

      <SectionRows rows={inSection} unit={chosenUnit} off={off} state={state}
        onToggle={(id, on) => setOff(prev => { const n = new Set(prev); if (on) n.delete(id); else n.add(id); return n; })} />

      <Checkbox checked={remember} onChange={setRemember}
        label="Запомнить для шифров раздела — следующий импорт подставит сам" />
      {refusal && <p role="alert" className="text-body-medium text-error">{refusal.text}</p>}
      {outcome && <section aria-label="Результат массовой разноски" className="space-y-2">
        <p role="status" className="text-body-medium">Сопоставлено: {outcome.matched} · Пропущено: {outcome.skipped.length}</p>
        <ul className="text-body-small text-on-surface-variant">
          {outcome.skipped.map(item => <li key={item.rowId}>
            {rows.find(row => row.id === item.rowId)?.name ?? `Строка ${item.order}`} · {item.text}
          </li>)}
        </ul>
      </section>}

      {creating && (
        <NewWorkTypeStep sourceUnit={chosenUnit} onBack={() => setCreating(false)}
          onCreated={made => { state.add(made); setCreating(false); }} />
      )}

      <Footer canCreate={canCreate} onNew={() => setCreating(true)} hint={hint}>
        {next && (
          <ModalAction variant="outlined" disabled={!ready || busy} onClick={() => submit('next')}>Сопоставить и к следующему</ModalAction>
        )}
        <ModalPrimary disabled={!ready} loading={busy} onClick={() => submit('close')}>
          Сопоставить {picked.length ? rowsWord(picked.length) : ''}
        </ModalPrimary>
      </Footer>
    </div>
  </Modal>;
}

/** Строки раздела в окне: ждущие выбранной единицы — с флажком, остальные — почему не в выборе. */
function SectionRows({ rows, unit, off, state, onToggle }: {
  rows: readonly EstimateRow[];
  unit: string | null;
  off: ReadonlySet<string>;
  state: AssignmentTableState;
  onToggle: (id: string, on: boolean) => void;
}) {
  const names = useWorkTypeNames();
  const works = rows.filter(r => r.kind === 'work');
  const pickable = (r: EstimateRow) => waiting(r) && r.sourceUnit === unit;
  const columns: DataGridColumn<EstimateRow>[] = [
    {
      key: 'pick', label: 'Выбрать', width: 'w-10',
      cell: r => (pickable(r)
        ? <Checkbox checked={!off.has(r.id)} onChange={on => onToggle(r.id, on)} aria-label={`Строка ${rowNumber(r)}`} />
        : null),
    },
    { key: 'number', label: '№', width: 'w-14', cell: r => <span className="tabular-nums text-on-surface-variant">{rowNumber(r)}</span> },
    { key: 'name', label: 'Строка', wrap: true, rowHeader: true, cell: r => <span className="text-body-medium">{r.name}</span> },
    {
      key: 'volume', label: 'Объём', align: 'right', width: 'w-24',
      cell: r => <span className="tabular-nums">{r.sourceVolume === null ? '' : formatQuantity(r.sourceVolume)} {r.sourceUnit}</span>,
    },
    {
      key: 'becomes', label: 'В плане станет', width: 'w-56', wrap: true,
      cell: r => {
        if (r.workTypeId) return (
          <span className="text-body-small text-on-surface-variant">
            {names.data?.names.get(r.workTypeId) ?? '…'}{r.volume !== null ? ` · ${formatQuantity(r.volume)}` : ''}
            {r.marks.some(m => m.code === 'remembered') && <> <StatusText tone="quiet">запомнено</StatusText></>}
          </span>
        );
        if (!waiting(r)) return null;
        if (r.sourceUnit !== unit) return <span className="text-body-small text-warning">другая единица — останется ждать</span>;
        if (off.has(r.id)) return <span className="text-body-small text-on-surface-variant">не отмечена — останется ждать</span>;
        if (state.hasExplicit) return <StatusText tone="warning">Нужен ввод по строке</StatusText>;
        return <div className="tabular-nums text-body-medium">{state.rows.map(assignment => {
          const v = assignment.value === null ? null : planVolume(r, assignment.value);
          return v === null ? null : <div key={assignment.key}>{formatQuantity(v)} {assignment.unitName}</div>;
        })}</div>;
      },
    },
  ];
  return <DataGrid columns={columns} rows={works} rowKey={r => r.id} fixed density="compact"
    tone={r => (r.marks.some(m => m.code === 'unit-changed') ? 'warning' : null)} />;
}

function RowMatch({ row, match, title, revision, seen, setVersion, busy, onClose }: Common & {
  row: EstimateRow;
  match: ReturnType<typeof useMatchRow>;
}) {
  const toast = useSnackbar();
  const names = useWorkTypeNames();
  const state = useWorkAssignmentTable(row.sourceUnit, false, row);
  const [remember, setRemember] = useState(true);
  const [refusal, setRefusal] = useState<PlanRefusal | null>(null);
  const [creating, setCreating] = useState(false);
  const canCreate = useCan().permission('core.worktypes.edit') && !state.types.data?.missing;
  const remembered = row.marks.find(m => m.code === 'remembered');
  const current = row.workTypeId ? names.data?.names.get(row.workTypeId) ?? '…' : null;

  const send = (choice: typeof state.choice, done: (version: string) => void) => {
    setRefusal(null);
    match.mutate({ lineId: row.id, version: seen, choice, remember }, {
      onSuccess: result => { setVersion(result.version); done(result.version); },
      onError: e => { setRefusal(planRefusal(e)); setVersion(null); },
    });
  };
  const submit = () => {
    if (!state.choice) return;
    send(state.choice, () => {
      toast.success(`Строка ${rowNumber(row)} — «${state.primary?.target?.name}»`);
      onClose();
    });
  };
  // Отмена подстановки и снятие — одним действием сервера (`clear`): строка возвращается в «не сопоставлена».
  // Запомненное при этом остаётся — его меняют и забывают в списке запомненного.
  const clear = () => send(null, () => {
    toast.success(`Строка ${rowNumber(row)} снова ждёт сопоставления`);
    onClose();
  });

  return <Modal open onOpenChange={open => { if (!open) onClose(); }} title={title} wide busy={busy} isDirty={state.dirty}>
    <div className="space-y-4">
      <div className="rounded-md bg-surface-container px-3 py-2 space-y-0.5">
        <p className="font-mono text-body-small text-on-surface-variant">{row.rateCode}</p>
        <p className="text-body-medium text-on-surface">{row.name}</p>
        <p className="text-body-small text-on-surface-variant tabular-nums">
          {row.sourceVolume !== null ? formatQuantity(row.sourceVolume) : '—'} {row.sourceUnit} · ред. {revision.number}
        </p>
      </div>

      {(current || remembered) && (
        <div className="flex flex-wrap items-center gap-2 text-body-medium">
          {current && <span className="text-on-surface-variant">Основной вид: <b className="font-medium text-on-surface">{current}</b></span>}
          {remembered && <StatusText tone="quiet" title={remembered.text}>запомнено</StatusText>}
          <Button variant="text" disabled={busy} onClick={clear}>
            {remembered ? 'Отменить подстановку' : 'Снять сопоставление'}
          </Button>
        </div>
      )}

      <WorkAssignmentTable state={state} sourceVolume={row.sourceVolume} sample={rowNumber(row)} />
      <Checkbox checked={remember} onChange={setRemember}
        label={state.hasExplicit ? 'Запомнить состав — явные объёмы вводятся при следующем импорте'
          : row.rateCode ? `Запомнить для шифра «${row.rateCode}» — следующий импорт подставит сам` : 'Запомнить для шифра'} />
      {refusal && <p role="alert" className="text-body-medium text-error">{refusal.text}</p>}

      {creating && (
        <NewWorkTypeStep sourceUnit={row.sourceUnit} onBack={() => setCreating(false)}
          onCreated={made => { state.add(made); setCreating(false); }} />
      )}

      <Footer canCreate={canCreate} onNew={() => setCreating(true)} hint={state.missing}>
        <ModalPrimary disabled={state.choice === null} loading={busy} onClick={submit}>Сопоставить</ModalPrimary>
      </Footer>
    </div>
  </Modal>;
}

/**
 * Подвал тела: «Новый вид работы» слева — только с правом; без права его нет в разметке вовсе. Остальные
 * кнопки (`children`) — с ролью, как весь ряд.
 */
function Footer({ canCreate, onNew, hint, children }: {
  canCreate: boolean; onNew: () => void; hint: string | null; children: React.ReactNode;
}) {
  return (
    <ModalButtons className="border-t border-outline-variant pt-3">
      {canCreate && <ModalAction lead icon={Add} onClick={onNew}>Новый вид работы</ModalAction>}
      {hint && <ModalNote>{hint}</ModalNote>}
      <ModalExit />
      {children}
    </ModalButtons>
  );
}
