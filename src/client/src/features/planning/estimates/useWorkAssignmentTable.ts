import { useQueries } from '@tanstack/react-query';
import { useRef, useState } from 'react';
import { useUnitNames, type EstimateRow } from '@/shared/api/planningEstimates';
import {
  unitFactorQuery, useWorkTypeChoices, type WorkAssignmentChoice, type WorkMatchChoice, type WorkTypeChoice,
} from '@/shared/api/planningMatches';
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

type InitialRow = Pick<EstimateRow, 'workTypeId' | 'unitId' | 'factor'> & { assignments?: readonly WorkAssignmentChoice[] | null };

function initial(row?: InitialRow): Draft[] {
  if (row?.assignments?.length) return row.assignments.map((a, key) => ({
    key, workTypeId: a.workTypeId, unitId: a.unitId ?? null, primary: a.isPrimary, mode: a.mode,
    factor: a.factor == null ? '' : formatInput(a.factor),
    volume: a.mode === 'explicit' && a.volume != null ? formatInput(a.volume) : '',
  }));
  return [{ ...blank(0, true), workTypeId: row?.workTypeId ?? '', unitId: row?.unitId ?? null,
    factor: row?.factor == null ? '' : formatInput(row.factor) }];
}

function explicit(text: string) {
  const clean = text.trim().replace(',', '.');
  if (!/^\d+(?:\.\d{1,6})?$/.test(clean)) return null;
  const amount = Number(clean);
  return amount < 1e12 ? amount : null;
}

export function useWorkAssignmentTable(sourceUnit: string | null, batch: boolean, row?: InitialRow) {
  const types = useWorkTypeChoices();
  const groups = useWorkTypeGroups(!!types.data && !types.data.missing);
  const [branch, setBranch] = useState('');
  const [saved, setSaved] = useState(() => initial(row));
  const [drafts, setDrafts] = useState(saved);
  const next = useRef(drafts.length);
  const filtered = useWorkTypeChoices(!!branch, branch);
  const choices = branch ? filtered.data?.items : types.data?.items;
  const targets = drafts.map(draft => {
    const target = types.data?.items.find(type => type.id === draft.workTypeId);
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
    const factor = draft.factor.trim() ? parseFactor(draft.factor) : suggested;
    const value = draft.mode === 'explicit' ? explicit(draft.volume) : factor;
    const missing = !target ? 'Выберите действующий вид работы.' : !unitId ? 'У вида работы нет единицы.'
      : draft.mode === 'explicit' ? batch || value !== null ? null : 'Укажите объём.'
      : value !== null && value < 1e12 ? null
      : draft.factor.trim() ? 'Коэффициент — положительное число.'
      : suggestion.data?.reason ?? (suggestion.isError ? apiError(suggestion.error, 'Коэффициент не посчитался.') : 'Введите коэффициент.');
    return { ...draft, target, unitId, unitName, suggested, value, missing };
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
    const key = next.current++;
    setDrafts(current => current.length === 1 && !current[0].workTypeId && type
      ? [blank(current[0].key, true, type)] : [...current, blank(key, current.length === 0, type)]);
  }
  const dirty = drafts.length !== saved.length || drafts.some((draft, index) => {
    const before = saved[index];
    return draft.workTypeId !== before.workTypeId || draft.unitId !== before.unitId || draft.primary !== before.primary
      || draft.mode !== before.mode || draft.factor !== before.factor || draft.volume !== before.volume;
  });
  return { rows, types, groups, branch, setBranch, filtered, choices, choice, assignments, missing, batch, sourceUnit,
    primary, dirty, markSaved: () => setSaved(drafts), hasExplicit: rows.some(x => x.mode === 'explicit'), update, remove, add,
    makePrimary: (key: number) => setDrafts(current => current.map(item => ({ ...item, primary: item.key === key }))),
    resetFactors: () => setDrafts(current => current.map(item => ({ ...item, factor: '' }))),
  };
}

export type AssignmentTableState = ReturnType<typeof useWorkAssignmentTable>;
