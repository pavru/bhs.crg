import { useState } from 'react';
import { sameNonProjectLine, useNonProjectAssignmentLinks, useNonProjectWorkTypesById,
  type NonProjectLine, type NonProjectReport } from '@/shared/api/nonProjectWork';
import type { ReportShift } from '@/shared/api/workReports';
import { formatDatePrecise } from '@/shared/format/format';
import { Banner } from '@/shared/ui/Banner';
import { Button } from '@/shared/ui/Button';
import { Card } from '@/shared/ui/Card';
import { Checkbox } from '@/shared/ui/Checkbox';
import { StatusText } from '@/shared/ui/StatusText';
import { isConflict } from '@/shared/utils/apiError';
import { reportShifts, reportStatuses } from '../entry/reportPresentation';

function describe(line?: NonProjectLine) {
  if (!line) return 'Строка удалена';
  const volume = line.volume == null ? null : [line.volume, line.unitName].filter(value => value != null).join(' ');
  return [line.workTypeName || line.description || 'Работа', volume, line.comment,
    line.dailyAssignmentId && 'По заданию'].filter(Boolean).join(' · ');
}

export function ReportComparison({ remote, base, day, shift, lines, hours, compareAll, correction, onKeepShift, onReread, onApply }: {
  remote: NonProjectReport; base?: NonProjectReport; compareAll?: boolean; correction?: boolean; day: string; shift: ReportShift;
  onKeepShift?: () => void;
  onReread?: () => void;
  lines: NonProjectLine[]; hours: string; onApply: (lines: NonProjectLine[], hours: string) => void;
}) {
  const [choices, choose] = useState<Record<string, boolean>>({});
  const [unitConfirmations, confirmUnit] = useState<Record<string, string>>({});
  const sameShift = remote.date === day && remote.shift === shift;
  const original = new Map(base?.lines.map(line => [line.id, line]));
  const office = new Map(remote.lines.map(line => [line.id, line]));
  const mine = new Map(lines.map(line => [line.id, line]));
  for (const line of lines) {
    if (!line.dailyAssignmentId) continue;
    const linked = remote.lines.find(item => item.dailyAssignmentId === line.dailyAssignmentId);
    if (!linked || mine.has(linked.id)) continue;
    const previous = original.get(line.id);
    // В Field прежнюю строку могли сделать самостоятельной и заново перенести задание.
    // Сверяем объём с новой связанной строкой, оставляя прежнюю работу из Field.
    const independent = office.get(line.id);
    if (independent) {
      if (previous?.dailyAssignmentId !== line.dailyAssignmentId) continue;
      mine.set(line.id, independent);
    } else {
      mine.delete(line.id);
    }
    if (previous && !original.has(linked.id)) original.set(linked.id, previous);
    mine.set(linked.id, { ...line, id: linked.id });
  }
  const ids = new Set([...office.keys(), ...mine.keys()]);
  const compared = [...ids].map(id => {
    const local = mine.get(id);
    const server = office.get(id);
    const initial = original.get(id);
    const changed = compareAll || !sameNonProjectLine(local, initial);
    const takeLocal = changed && (choices[id] ?? sameNonProjectLine(server, initial));
    // Уже записанная связь переживает отмену. Вновь записываемую проверяем на дату и сотрудника отчёта.
    const assignmentId = local?.dailyAssignmentId !== server?.dailyAssignmentId ? local?.dailyAssignmentId : undefined;
    return { id, local, server, takeLocal, assignmentId, choice: changed && !sameNonProjectLine(local, server) };
  });
  const assignmentIds = sameShift ? [...new Set(compared.flatMap(({ choice, assignmentId }) =>
    choice && assignmentId ? [assignmentId] : []))].sort() : [];
  const assignmentLinks = useNonProjectAssignmentLinks(remote, assignmentIds);
  const activeAssignments = new Set(assignmentLinks.data);
  const rows = compared.map(row => {
    const detached = !!row.assignmentId && assignmentLinks.isSuccess && !activeAssignments.has(row.assignmentId);
    const fromForm = detached && row.local ? { ...row.local, dailyAssignmentId: null, assignmentCancelled: false } : row.local;
    return { ...row, detached, fromForm };
  });
  const catalogIds = sameShift ? [...new Set(rows.flatMap(({ takeLocal, fromForm, server }) =>
    takeLocal && fromForm?.workTypeId && server?.workTypeId !== fromForm.workTypeId ? [fromForm.workTypeId] : []))].sort() : [];
  const catalog = useNonProjectWorkTypesById(catalogIds);
  const known = new Map(catalog.data?.map(item => [item.id, item]));
  if (!sameShift) return <Banner tone="warning" actions={onKeepShift
    ? [{ label: 'Оставить ввод на исходной смене', onClick: onKeepShift }] : undefined}>
    Отчёт перенесли на {formatDatePrecise(remote.date)} · {reportShifts[remote.shift]}.
    Можно скопировать ввод в новый черновик исходной смены. Перенесённый отчёт останется без изменений.
  </Banner>;

  const unitChoices = rows.flatMap<{ id: string; value: string; label: string; before: NonProjectLine; line: NonProjectLine | null }>(
    ({ id, takeLocal, fromForm, server }) => {
      if (!takeLocal || !fromForm?.workTypeId) return [];
      const persisted = server?.workTypeId === fromForm.workTypeId ? server : undefined;
      const active = known.get(fromForm.workTypeId);
      // Справочник проверяет доступность вида. Единица действующего задания закреплена при его выдаче.
      const unit = persisted ?? (fromForm.dailyAssignmentId ? undefined : active);
      if (unit?.unitId && unit.unitId !== fromForm.unitId) {
        const unitName = unit.unitName ? ` ${unit.unitName}` : '';
        const dropLink = !!fromForm.dailyAssignmentId && fromForm.dailyAssignmentId !== persisted?.dailyAssignmentId;
        const action = dropLink ? ', снять связь с заданием' : '';
        return [{ id, value: unit.unitId, label: `Принять актуальную единицу${unitName}${action} и очистить объём`, before: fromForm,
          line: { ...fromForm, unitId: unit.unitId, unitName: unit.unitName, volume: null,
            ...(dropLink ? { dailyAssignmentId: null, assignmentCancelled: false } : {}) } }];
      }
      const unavailable = !persisted && catalog.isSuccess && !active;
      if (!unavailable) return [];
      const description = fromForm.workTypeName || fromForm.description;
      const action = fromForm.dailyAssignmentId ? ', снять связь с заданием' : '';
      return [{ id, value: 'description', label: `Вид работы недоступен. Сохранить свободное описание${action} и очистить объём`,
        before: fromForm, line: description ? { ...fromForm, description, workTypeId: null, workTypeName: null,
          unitId: null, unitName: null, volume: null,
          ...(fromForm.dailyAssignmentId ? { dailyAssignmentId: null, assignmentCancelled: false } : {}) } : null }];
    },
  );
  const unitsByLine = new Map(unitChoices.map(item => [item.id, item]));
  const checkingLinks = assignmentIds.length > 0 && (assignmentLinks.isPending || assignmentLinks.isFetching);
  const reportChanged = isConflict(assignmentLinks.error);
  const linksReady = !checkingLinks && (!rows.some(row => row.takeLocal && row.assignmentId) || assignmentLinks.isSuccess);
  const unitsReady = !catalogIds.length || (catalog.isSuccess && !catalog.isFetching);
  const canApply = !reportChanged && linksReady && unitsReady &&
    unitChoices.every(item => item.line && unitConfirmations[item.id] === item.value);
  const result = rows.flatMap(row => {
    const unit = unitsByLine.get(row.id);
    return (unit?.line && unitConfirmations[row.id] === unit.value ? unit.line : row.takeLocal ? row.fromForm : row.server) ?? [];
  });
  const remoteHours = remote.hours == null ? '' : String(remote.hours);
  const oldHours = base?.hours == null ? '' : String(base.hours);
  const compareHours = (compareAll || hours !== oldHours) && hours !== remoteHours;
  const localHours = compareHours && (choices.hours ?? oldHours === remoteHours);
  return <Card title="Сверка отчёта" actions={
    <Button disabled={!canApply} onClick={() => onApply(result, localHours ? hours : remoteHours)}>Применить к форме</Button>
  }>
    <StatusText>На сервере · {reportStatuses[remote.status]}</StatusText>
    {compareHours && <Checkbox checked={localHours}
      label={'Взять введённые часы · ' + (hours || 'не указаны')}
      description={'На сервере · ' + (remoteHours || 'не указаны')}
      onChange={value => choose({ ...choices, hours: value })} />}
    {rows.filter(row => row.choice).map(row => <Checkbox key={row.id} checked={row.takeLocal}
      label={(row.detached ? 'Взять из формы без связи с заданием · ' : 'Взять из формы · ') + describe(row.fromForm)}
      description={'На сервере · ' + describe(row.server)}
      onChange={value => choose({ ...choices, [row.id]: value })} />)}
    {checkingLinks && <p role="status">Проверяем состояние заданий…</p>}
    {reportChanged && <Banner tone="warning" actions={onReread ? [{ label: 'Перечитать отчёт', onClick: onReread }] : undefined}>
      Отчёт изменился во время проверки заданий. Перечитайте его перед сверкой.
    </Banner>}
    {!reportChanged && assignmentIds.length > 0 && assignmentLinks.isError && <Banner tone="error"
      actions={[{ label: 'Повторить', onClick: () => void assignmentLinks.refetch() }]}>Не удалось проверить состояние заданий.</Banner>}
    {catalogIds.length > 0 && catalog.isFetching && <p role="status">Проверяем единицы видов работ…</p>}
    {catalogIds.length > 0 && catalog.isError && <Banner tone="error"
      actions={[{ label: 'Повторить', onClick: () => void catalog.refetch() }]}>Не удалось проверить единицы видов работ.</Banner>}
    {unitChoices.map(item => item.line
      ? <Checkbox key={item.id} checked={unitConfirmations[item.id] === item.value} label={item.label}
        description={describe(item.before)}
        onChange={checked => confirmUnit(current => ({ ...current, [item.id]: checked ? item.value : '' }))} />
      : <Banner key={item.id} tone="warning">Вид работы недоступен. Снимите выбор этой строки перед применением сверки.</Banner>)}
    <p>После сверки · {(localHours ? hours : remoteHours) || '—'} ч</p>
    {result.map(line => <p key={line.id}>{describe(line)}</p>)}
    {!correction && remote.status === 'accepted' && <Banner tone="info">Сохранение изменений вернёт отчёт в приёмку.</Banner>}
  </Card>;
}
