import { useState } from 'react';
import type { NonProjectLine, NonProjectReport } from '@/shared/api/nonProjectWork';
import type { ReportShift } from '@/shared/api/workReports';
import { formatDatePrecise } from '@/shared/format/format';
import { Banner } from '@/shared/ui/Banner';
import { Button } from '@/shared/ui/Button';
import { Card } from '@/shared/ui/Card';
import { Checkbox } from '@/shared/ui/Checkbox';
import { StatusText } from '@/shared/ui/StatusText';
import { reportShifts, reportStatuses } from '../entry/reportPresentation';

function same(a?: NonProjectLine, b?: NonProjectLine) {
  if (!a || !b) return a === b;
  return (a.workTypeId ?? null) === (b.workTypeId ?? null) && (a.unitId ?? null) === (b.unitId ?? null) &&
    (a.description ?? '') === (b.description ?? '') && (a.volume ?? null) === (b.volume ?? null) &&
    (a.dailyAssignmentId ?? null) === (b.dailyAssignmentId ?? null) && (a.comment ?? '') === (b.comment ?? '');
}

function describe(line?: NonProjectLine) {
  if (!line) return 'Строка удалена';
  const volume = line.volume == null ? null : [line.volume, line.unitName].filter(value => value != null).join(' ');
  return [line.workTypeName || line.description || 'Работа', volume, line.comment,
    line.dailyAssignmentId && 'По заданию'].filter(Boolean).join(' · ');
}

export function ReportComparison({ remote, base, day, shift, lines, hours, compareAll, onKeepShift, onApply }: {
  remote: NonProjectReport; base?: NonProjectReport; compareAll?: boolean; day: string; shift: ReportShift;
  onKeepShift?: () => void;
  lines: NonProjectLine[]; hours: string; onApply: (lines: NonProjectLine[], hours: string) => void;
}) {
  const [choices, choose] = useState<Record<string, boolean>>({});
  if (remote.date !== day || remote.shift !== shift) {
    return <Banner tone="warning" actions={onKeepShift
      ? [{ label: 'Оставить ввод на исходной смене', onClick: onKeepShift }] : undefined}>
      Отчёт перенесли на {formatDatePrecise(remote.date)} · {reportShifts[remote.shift]}.
      Можно скопировать ввод в новый черновик исходной смены. Перенесённый отчёт останется без изменений.
    </Banner>;
  }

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
  const rows = [...ids].map(id => {
    const local = mine.get(id);
    const server = office.get(id);
    const initial = original.get(id);
    const changed = compareAll || !same(local, initial);
    const takeLocal = changed && (choices[id] ?? same(server, initial));
    return { id, local, server, takeLocal, choice: changed && !same(local, server) };
  });
  const result = rows.flatMap(row => (row.takeLocal ? row.local : row.server) ?? []);
  const remoteHours = remote.hours == null ? '' : String(remote.hours);
  const oldHours = base?.hours == null ? '' : String(base.hours);
  const compareHours = (compareAll || hours !== oldHours) && hours !== remoteHours;
  const localHours = compareHours && (choices.hours ?? oldHours === remoteHours);
  return <Card title="Сверка отчёта" actions={
    <Button onClick={() => onApply(result, localHours ? hours : remoteHours)}>Применить к форме</Button>
  }>
    <StatusText>На сервере · {reportStatuses[remote.status]}</StatusText>
    {compareHours && <Checkbox checked={localHours}
      label={'Взять введённые часы · ' + (hours || 'не указаны')}
      description={'На сервере · ' + (remoteHours || 'не указаны')}
      onChange={value => choose({ ...choices, hours: value })} />}
    {rows.filter(row => row.choice).map(row => <Checkbox key={row.id} checked={row.takeLocal}
      label={'Взять из формы · ' + describe(row.local)} description={'На сервере · ' + describe(row.server)}
      onChange={value => choose({ ...choices, [row.id]: value })} />)}
    <p>После сверки · {(localHours ? hours : remoteHours) || '—'} ч</p>
    {result.map(line => <p key={line.id}>{describe(line)}</p>)}
    {remote.status === 'accepted' && <Banner tone="info">Сохранение изменений вернёт отчёт в приёмку.</Banner>}
  </Card>;
}
