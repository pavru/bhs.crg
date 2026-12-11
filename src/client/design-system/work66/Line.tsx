import { useState } from 'react';
import { Banner } from '@/shared/ui/Banner';
import { Button } from '@/shared/ui/Button';
import { Select, SelectItem } from '@/shared/ui/Select';
import { TextField } from '@/shared/ui/TextField';
import { levels, losesLink, types, type Kind, type Line } from './model';

export function LineSummary({ row }: { row: Line }) {
  return <>
    <strong>{types[row.kind].name}</strong>
    <p className="w66-muted">{levels[row.level]} · {row.amount} {types[row.kind].unit}
      {row.option && ` · ${row.option}`}</p>
    <p className="w66-muted">{row.assignment ? `Задание ${row.assignment.id}` : 'Ручная строка'}
      {row.photos > 0 && ` · Фото: ${row.photos}`}</p>
    {row.note && <p className="w66-muted">{row.note}</p>}
  </>;
}

export function LineEditor({ row, hasSections, save, cancel }: {
  row: Line; hasSections: boolean; save: (row: Line) => void; cancel: () => void;
}) {
  const [value, setValue] = useState(row);
  const [checked, setChecked] = useState(false);
  const type = types[value.kind];
  const missingAmount = !value.amount.trim() || !(Number(value.amount.replace(',', '.')) > 0);
  const missingOption = type.options.length > 0 && !value.option;
  const update = (patch: Partial<Line>) => setValue(old => ({ ...old, ...patch }));
  return <form className="w66-stack" noValidate onSubmit={event => {
    event.preventDefault();
    setChecked(true);
    if (!value.level || missingAmount || missingOption) return;
    save(value);
  }}>
    <Select label="Вид работы" value={value.kind} onValueChange={raw => {
      const kind = raw as Kind;
      if (kind !== value.kind) update({ kind, option: '', amount: types[kind].unit === type.unit ? value.amount : '' });
    }}>
      {Object.entries(types).map(([id, entry]) => <SelectItem key={id} value={id}>{entry.name}</SelectItem>)}
    </Select>
    {type.options.length > 0 && <div>
      <Select label="Вариант работы" value={value.option} placeholder="Выберите вариант"
        onValueChange={option => update({ option })}>
        {type.options.map(option => <SelectItem key={option} value={option}>{option}</SelectItem>)}
      </Select>
      {checked && missingOption && <p role="alert" className="text-error text-body-small">Укажите вариант работы.</p>}
    </div>}
    {hasSections ? <div>
      <Select label="Уровень работы" value={value.level} placeholder="Выберите уровень"
        onValueChange={level => update({ level })}>
        {Object.entries(levels).map(([id, name]) => <SelectItem key={id} value={id}>{name}</SelectItem>)}
      </Select>
      {checked && !value.level && <p role="alert" className="text-error text-body-small">
        Выберите раздел или «По стройке в целом».
      </p>}
    </div> : <p className="w66-muted">По стройке в целом · у стройки нет разделов</p>}
    <TextField label={`Объём, ${type.unit}`} inputMode="decimal" value={value.amount}
      onChange={event => update({ amount: event.target.value })} />
    {checked && missingAmount && <p role="alert" className="text-error text-body-small">Введите объём больше нуля.</p>}
    <TextField label="Комментарий" value={value.note} onChange={event => update({ note: event.target.value })} />
    {losesLink(value) && <Banner tone="warning">
      При сохранении отчёта связь с заданием {value.assignment?.id} будет снята. Эта строка больше не войдёт в факт задания.
    </Banner>}
    <div className="w66-actions">
      <Button variant="text" onClick={cancel}>Назад к строкам</Button>
      <Button type="submit" variant="tonal">Применить к строке</Button>
    </div>
  </form>;
}
