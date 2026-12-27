import { useQueries } from '@tanstack/react-query';
import { useRef, useState } from 'react';
import { useUnitNames, type EstimateRow } from '@/shared/api/planningEstimates';
import {
  unitFactorQuery, useWorkTypeChoices, workTypeChoice,
  type ExactWorkMatchChoice, type WorkAssignmentChoice, type WorkMatchChoice, type WorkTypeChoice,
} from '@/shared/api/planningMatches';
import type { CommonDataEntry } from '@/shared/api/types';
import { useWorkTypeGroups } from '@/shared/api/workTypeGroups';
import { formatInput } from '@/shared/format/format';
import { apiError } from '@/shared/utils/apiError';
import { parseFactor } from './matchRows';

type Mode = WorkAssignmentChoice['mode'];
interface Draft {
  key: number;
  workTypeId: string;
  unitId: string | null;
  primary: boolean;
  mode: Mode;
  factor: string;
  volume: string;
}

function blank(key: number, primary: boolean, type?: WorkTypeChoice): Draft {
  return { key, workTypeId: type?.id ?? '', unitId: type?.unitId ?? null, primary, mode: 'factor', factor: '', volume: '' };
}

type InitialRow = Pick<EstimateRow, 'workTypeId' | 'unitId' | 'factor' | 'factorExact'> & {
  assignments?: readonly (WorkAssignmentChoice & { factorExact?: string | null; volumeExact?: string | null })[] | null;
};

function exactInput(exact: string | null | undefined, previous: number | null | undefined) {
  return exact === undefined ? formatInput(previous) : exact?.replace('.', ',') ?? '';
}

function exactValue(input: string, factor: boolean): string | null {
  const clean = (factor ? input.replace(/\s/g, '') : input.trim()).replace(',', '.');
  const match = /^(\d+)(?:\.(\d+))?$/.exec(clean);
  if (!match) return null;
  const whole = match[1].replace(/^0+(?=\d)/, '');
  const rawFraction = match[2] ?? '';
  const fraction = rawFraction.replace(/0+$/, '');
  if (whole.length > 12 || (factor ? fraction : rawFraction).length > 6) return null;
  if (factor && whole === '0' && !fraction) return null;
  return fraction ? `${whole}.${fraction}` : whole;
}

function initial(row?: InitialRow): Draft[] {
  if (row?.assignments?.length) return row.assignments.map((a, key) => ({
    key, workTypeId: a.workTypeId, unitId: a.unitId ?? null, primary: a.isPrimary, mode: a.mode,
    factor: exactInput(a.factorExact, a.factor),
    volume: a.mode === 'explicit' ? exactInput(a.volumeExact, a.volume) : '',
  }));
  return [{ ...blank(0, true), workTypeId: row?.workTypeId ?? '', unitId: row?.unitId ?? null,
    factor: exactInput(row?.factorExact, row?.factor) }];
}

function explicit(text: string) {
  const clean = text.trim().replace(',', '.');
  if (!/^\d+(?:\.\d{1,6})?$/.test(clean)) return null;
  const amount = Number(clean);
  return amount < 1e12 ? amount : null;
}

export function useWorkAssignmentTable(sourceUnit: string | null, batch: boolean, row?: InitialRow,
  savedRecords?: ReadonlyMap<string, CommonDataEntry>) {
  const types = useWorkTypeChoices();
  const groups = useWorkTypeGroups(!!types.data && !types.data.missing);
  const [branch, setBranch] = useState('');
  const [saved, setSaved] = useState(() => initial(row));
  const [drafts, setDrafts] = useState(saved);
  const next = useRef(drafts.length);
  const filtered = useWorkTypeChoices(!!branch, branch);
  const choices = branch ? filtered.data?.items : types.data?.items;
  const targets = drafts.map(draft => {
    // Карточка прежнего корня доступна для правки сохранённого назначения по UUID.
    const savedRecord = saved.some(item => item.key === draft.key && item.workTypeId === draft.workTypeId)
      ? savedRecords?.get(draft.workTypeId) : undefined;
    const target = types.data?.items.find(type => type.id === draft.workTypeId)
      ?? (savedRecord && !savedRecord.archived ? workTypeChoice(savedRecord) : undefined);
    const unitId = draft.mode === 'explicit' ? target?.unitId : draft.unitId ?? target?.unitId;
    return { target, unitId: unitId ?? null };
  });
  const customUnits = useUnitNames(targets.filter(x => x.unitId && x.unitId !== x.target?.unitId).map(x => x.unitId!));
  const suggestions = useQueries({ queries: drafts.map((draft, index) =>
    unitFactorQuery(sourceUnit, draft.mode === 'factor' ? targets[index].unitId : null)) });
  const rows = drafts.map((draft, index) => {
    const { target, unitId } = targets[index];
    const unitName = target?.unitId === unitId ? target?.unitName : unitId ? customUnits.get(unitId) : null;
    const suggestion = suggestions[index];
    const suggested = suggestion.data?.factor ?? null;
    const factor = batch && draft.factor.trim() ? parseFactor(draft.factor) : suggested;
    const value = batch ? draft.mode === 'explicit' ? explicit(draft.volume) : factor : null;
    const missing = !target ? 'Выберите действующий вид работы.' : !unitId ? 'У вида работы нет единицы.'
      : draft.mode === 'explicit' ? batch || value !== null ? null : 'Укажите объём.'
      : value !== null && value < 1e12 ? null
      : draft.factor.trim() ? 'Коэффициент — положительное число.'
      : suggestion.data?.reason ?? (suggestion.isError ? apiError(suggestion.error, 'Коэффициент не посчитался.') : 'Введите коэффициент.');
    const suggestedExact = suggestion.data?.factorExact === undefined
      ? suggested === null ? null : String(suggested) : suggestion.data.factorExact;
    const named = draft.mode === 'factor' ? draft.factor : draft.volume;
    const exact = batch ? null : exactValue(named, draft.mode === 'factor');
    const exactMissing = !target || !unitId ? missing
      : draft.mode === 'factor' && !named.trim() ? suggestedExact === null ? missing : null
      : exact !== null ? null
      : draft.mode === 'factor' ? 'Введите положительный коэффициент: до 12 целых и 6 дробных знаков.'
      : 'Введите количество: до 12 целых и 6 дробных знаков. Ноль можно указать явно.';
    return { ...draft, target, unitId, unitName, suggested, value, missing, suggestedExact, exact, exactMissing };
  });

  const primary = rows.find(row => row.primary);
  const missing = !primary ? 'Выберите основной вид работы.' : rows.find(item => item.missing)?.missing ?? null;
  const assignments: WorkAssignmentChoice[] = rows.map(item => ({
    workTypeId: item.workTypeId, unitId: item.unitId, isPrimary: item.primary, mode: item.mode,
    ...(item.mode === 'factor' ? { factor: item.factor.trim() ? item.value : undefined }
      : batch ? {} : { volume: item.value }),
  }));
  let choice: WorkMatchChoice | null = null;
  if (!missing) {
    const [item] = assignments;
    choice = assignments.length === 1 && item.mode === 'factor'
      ? { workTypeId: item.workTypeId, unitId: item.unitId, factor: item.factor }
      : { assignments };
  }
  const exactMissing = !primary ? 'Выберите основной вид работы.' : rows.find(item => item.exactMissing)?.exactMissing ?? null;
  let exactChoice: ExactWorkMatchChoice | null = null;
  if (!batch && !exactMissing) {
    const exactAssignments: Extract<ExactWorkMatchChoice, { assignments: unknown }>['assignments'] = rows.map(item => ({
      workTypeId: item.workTypeId, unitId: item.unitId, isPrimary: item.primary, mode: item.mode,
      ...(item.mode === 'factor' ? { factor: item.exact ?? undefined } : { volume: item.exact ?? undefined }),
    }));
    const [item] = exactAssignments;
    exactChoice = exactAssignments.length === 1 && item.mode === 'factor'
      ? { workTypeId: item.workTypeId, unitId: item.unitId, factor: item.factor }
      : { assignments: exactAssignments };
  }
  const update = (key: number, patch: Partial<Draft>) => setDrafts(current =>
    current.map(item => item.key === key ? { ...item, ...patch } : item));
  function remove(key: number) {
    setDrafts(current => {
      const remainder = current.filter(item => item.key !== key);
      if (remainder.length === 1) return [{ ...remainder[0], primary: true }];
      return remainder;
    });
  }
  function add(type?: WorkTypeChoice) {
    const replaceBlank = drafts.length === 1 && !drafts[0].workTypeId && !!type;
    const key = replaceBlank ? drafts[0].key : next.current++;
    setDrafts(current => replaceBlank
      ? [blank(key, true, type)] : [...current, blank(key, current.length === 0, type)]);
    return key;
  }
  const dirty = drafts.length !== saved.length || drafts.some((draft, index) => {
    const before = saved[index];
    return draft.workTypeId !== before.workTypeId || draft.unitId !== before.unitId || draft.primary !== before.primary
      || draft.mode !== before.mode || draft.factor !== before.factor || draft.volume !== before.volume;
  });
  return { rows, types, groups, branch, setBranch, filtered, choices, choice, assignments, missing, batch, sourceUnit,
    primary, dirty, exactChoice, exactMissing, markSaved: () => setSaved(drafts), hasExplicit: rows.some(x => x.mode === 'explicit'), update, remove, add,
    makePrimary: (key: number) => setDrafts(current => current.map(item => ({ ...item, primary: item.key === key }))),
    resetFactors: () => setDrafts(current => current.map(item => ({ ...item, factor: '' }))),
  };
}

export type AssignmentTableState = ReturnType<typeof useWorkAssignmentTable>;
