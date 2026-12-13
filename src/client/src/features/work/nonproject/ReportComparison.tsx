import { useState } from 'react';
import type { NonProjectLine, NonProjectReport } from '@/shared/api/nonProjectWork';
import type { ReportShift } from '@/shared/api/workReports';
import { Banner } from '@/shared/ui/Banner';
import { Button } from '@/shared/ui/Button';
import { Card } from '@/shared/ui/Card';
import { Checkbox } from '@/shared/ui/Checkbox';
import { StatusText } from '@/shared/ui/StatusText';
import { reportStatuses } from '../entry/reportPresentation';

function same(a?: NonProjectLine, b?: NonProjectLine) {
  if (!a || !b) return a === b;
  return (a.workTypeId ?? null) === (b.workTypeId ?? null) && (a.unitId ?? null) === (b.unitId ?? null) &&
    (a.description ?? '') === (b.description ?? '') && (a.volume ?? null) === (b.volume ?? null) &&
    (a.dailyAssignmentId ?? null) === (b.dailyAssignmentId ?? null) && (a.comment ?? '') === (b.comment ?? '');
}

function describe(line?: NonProjectLine) {
  if (!line) return 'Строка удалена';
  return [line.workTypeName || line.description || 'Работа', line.volume, line.comment,
    line.dailyAssignmentId && 'По заданию'].filter(Boolean).join(' · ');
}

export function ReportComparison({ remote, base, day, shift, lines, hours, compareAll, onApply }: {
  remote: NonProjectReport; base?: NonProjectReport; compareAll?: boolean; day: string; shift: ReportShift;
  lines: NonProjectLine[]; hours: string; onApply: (lines: NonProjectLine[], hours: string) => void;
}) {
  const [choices, choose] = useState<Record<string, boolean>>({});
  if (remote.date !== day || remote.shift !== shift) {
    return <Banner tone="warning">В отчёте изменились дата или смена. Введённые данные сохранены в форме.</Banner>;
  }

  const original = new Map(base?.lines.map(line => [line.id, line]));
  const office = new Map(remote.lines.map(line => [line.id, line]));
  const mine = new Map(lines.map(line => {
    const linked = line.dailyAssignmentId && !office.has(line.id)
      ? remote.lines.find(item => item.dailyAssignmentId === line.dailyAssignmentId) : undefined;
    const id = linked?.id ?? line.id;
    return [id, { ...line, id }];
  }));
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
  return <Card title="Сверка отчёта">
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
    <Button onClick={() => onApply(result, localHours ? hours : remoteHours)}>Применить к форме</Button>
  </Card>;
}
