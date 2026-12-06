import { useState } from 'react';
import { Button } from '@/shared/ui/Button';
import { Card } from '@/shared/ui/Card';
import { DataGrid, type DataGridColumn } from '@/shared/ui/DataGrid';
import { Icon } from '@/shared/ui/Icon';
import { Add, Apartment, ArrowBack, Edit, Remove, Undo } from '@/shared/ui/icons';
import { LIST_CONTAINER, ListItem } from '@/shared/ui/ListItem';
import { RowActionsMenu } from '@/shared/ui/RowActionsMenu';
import { StatusText, type StatusTone } from '@/shared/ui/StatusText';
import { quantity, workers, type Balance, type BalanceState, type Row, type RowState, type Variant, type Worker } from './sample';

const rowStates: Record<RowState, { title: string; tone: StatusTone }> = {
  assigned: { title: 'Назначено', tone: 'neutral' },
  pending: { title: 'Личное на приёмке', tone: 'warning' },
  completed: { title: 'Дневное выполнено', tone: 'success' },
  excluded: { title: 'Снято на дату', tone: 'quiet' },
};
const balanceStates: Record<BalanceState, { title: string; tone: StatusTone }> = {
  assigned: { title: 'Доступно к выполнению', tone: 'primary' },
  pending: { title: 'Объём на приёмке', tone: 'warning' },
  completed: { title: 'Общий объём выполнен', tone: 'success' },
};

function WorkState({ state }: { state: BalanceState }) {
  return <StatusText tone={balanceStates[state].tone}>{balanceStates[state].title}</StatusText>;
}

function PersonalState({ row }: { row: Row }) {
  return <div className="grid gap-1">
    <div><StatusText tone={rowStates[row.state].tone}>{rowStates[row.state].title}</StatusText></div>
    {row.scheduleState && <div><WorkState state={row.scheduleState} /></div>}
  </div>;
}

const balanceMetrics = [
  { key: 'total', label: 'Общий объём' },
  { key: 'accepted', label: 'Принято' },
  { key: 'submitted', label: 'Подано' },
  { key: 'remaining', label: 'Остаток' },
  { key: 'available', label: 'Доступно' },
] as const;

const balanceColumns: DataGridColumn<Balance>[] = [
  { key: 'work', label: 'Работа графика', rowHeader: true, wrap: true },
  ...balanceMetrics.map(metric => ({
    ...metric, width: 'w-24', align: 'right' as const,
    cell: (row: Balance) => quantity(row[metric.key], row.unit),
  })),
  { key: 'state', label: 'Состояние общего объёма', width: 'w-52', wrap: true, cell: row => <BalanceStatus row={row} /> },
];

function BalanceStatus({ row }: { row: Balance }) {
  return <div className="grid gap-1">
    <WorkState state={row.state} />
    {row.crewReview && <StatusText tone="warning">Нужна сверка бригады</StatusText>}
  </div>;
}

export function WorkBalances({ balances }: { balances: Balance[] }) {
  if (!balances.length) return null;
  return <section aria-labelledby="work62-balances" className="grid gap-2">
    <h2 id="work62-balances" className="text-title-medium">Объёмы по графику</h2>
    <div className="hidden lg:block">
      <DataGrid rows={balances} columns={balanceColumns} rowKey={row => row.work} density="compact" />
    </div>
    <div className="grid gap-2 lg:hidden">
      {balances.map(row => <Card key={row.work} title={row.work}>
        <BalanceStatus row={row} />
        <dl className="grid grid-cols-2 gap-3 sm:grid-cols-5">
          {balanceMetrics.map(metric => <div key={metric.key}>
            <dt className="text-label-medium text-on-surface-variant">{metric.label}</dt>
            <dd className="text-body-medium text-on-surface">{quantity(row[metric.key], row.unit)}</dd>
          </div>)}
        </dl>
      </Card>)}
    </div>
  </section>;
}

type Actions = {
  add: (employee: Worker) => void;
  edit: (row: Row) => void;
  toggle: (row: Row) => void;
};

type Group = { worker: Worker; rows: Row[] };

function AddWork({ worker, add }: { worker: Worker; add: Actions['add'] }) {
  return <Button variant="text" icon={<Icon icon={Add} size={18} aria-hidden />}
    aria-label={`Добавить работу: ${worker.name}`} onClick={() => add(worker)}>Добавить работу</Button>;
}

function WorkMenu({ row, actions }: { row: Row; actions: Actions }) {
  return <RowActionsMenu ariaLabel={`Действия: ${row.work}`} actions={[
    { key: 'edit', label: 'Уточнить объём', icon: Edit, onSelect: () => actions.edit(row) },
    row.state === 'excluded'
      ? { key: 'restore', label: 'Вернуть в задание', icon: Undo, onSelect: () => actions.toggle(row) }
      : { key: 'exclude', label: 'Убрать на этот день', icon: Remove, onSelect: () => actions.toggle(row) },
  ]} />;
}

function Avatar({ worker }: { worker: Worker }) {
  return <span aria-hidden className="grid size-9 place-items-center rounded-full bg-secondary-container text-label-large text-on-secondary-container">
    {worker.initials}
  </span>;
}

function workCount(rows: Row[]) {
  const count = rows.filter(row => row.state !== 'excluded').length;
  if (!count) return 'Нет работ';
  return `${count} ${count === 1 ? 'работа' : count < 5 ? 'работы' : 'работ'}`;
}

function RowList({ rows, actions }: { rows: Row[]; actions?: Actions }) {
  if (!rows.length) return <p className="px-4 py-4 text-body-medium text-on-surface-variant">На эту дату работ нет</p>;
  return <div className={`${LIST_CONTAINER} divide-y divide-outline-variant`}>
    {rows.map(row => <ListItem key={row.id} passive
      headline={<span className="whitespace-normal">{row.work}</span>}
      supporting={<div className="grid gap-1">
        <span>{row.section || 'По стройке в целом'}</span>
        <span>На день: {row.volume === null ? 'без объёма' : quantity(row.volume, row.unit)}</span>
        <PersonalState row={row} />
      </div>}
      action={actions && <WorkMenu row={row} actions={actions} />} />)}
  </div>;
}

function EmployeeCards({ groups, actions }: { groups: Group[]; actions: Actions }) {
  return <div className="grid gap-3 sm:grid-cols-2">
    {groups.map(({ worker, rows }) => <Card key={worker.id} title={worker.name}
      flush actions={<AddWork worker={worker} add={actions.add} />}>
      <RowList rows={rows} actions={actions} />
    </Card>)}
  </div>;
}

function EmployeeDetails({ groups, actions }: { groups: Group[]; actions: Actions }) {
  const [picked, setPicked] = useState(workers[0].id);
  const [opened, setOpened] = useState(false);
  const selected = groups.find(group => group.worker.id === picked) ?? groups[0];
  return <div className="grid items-start gap-3 lg:grid-cols-[minmax(15rem,0.8fr)_minmax(0,2fr)]">
    <div className={opened ? 'hidden lg:block' : undefined}>
      <Card title="Сотрудники" flush>
        <div className={`${LIST_CONTAINER} divide-y divide-outline-variant`}>
          {groups.map(({ worker, rows }) => <ListItem key={worker.id}
            leading={<Avatar worker={worker} />} headline={worker.name} supporting={workCount(rows)}
            selected={worker.id === selected.worker.id} onClick={() => { setPicked(worker.id); setOpened(true); }} />)}
        </div>
      </Card>
    </div>
    <div className={opened ? 'grid gap-2' : 'hidden lg:block'}>
      <div className="lg:hidden">
        <Button icon={<Icon icon={ArrowBack} size={18} aria-hidden />} onClick={() => setOpened(false)}>К сотрудникам</Button>
      </div>
      <Card title={selected.worker.name} flush
        actions={<AddWork worker={selected.worker} add={actions.add} />}>
        <RowList rows={selected.rows} actions={actions} />
      </Card>
    </div>
  </div>;
}

interface TableRow { id: string; worker: Worker; first: boolean; work?: Row }

function DayTable({ groups, actions }: { groups: Group[]; actions: Actions }) {
  const rows: TableRow[] = groups.flatMap<TableRow>(({ worker, rows }) => rows.length
    ? rows.map((work, index) => ({ id: work.id, worker, first: index === 0, work }))
    : [{ id: worker.id, worker, first: true }]);
  const columns: DataGridColumn<TableRow>[] = [
    { key: 'employee', label: 'Монтажник', width: 'w-48', rowHeader: true, wrap: true,
      cell: row => row.first ? row.worker.name : <span className="sr-only">{row.worker.name}</span> },
    { key: 'work', label: 'Работа', wrap: true, cell: ({ work }) => work ? <div className="grid gap-1">
      <span>{work.work}</span>
      <span className="text-label-medium text-on-surface-variant">{work.source === 'plan' ? 'Из графика' : 'Вручную'}</span>
    </div> : <span className="text-on-surface-variant">Нет работ</span> },
    { key: 'section', label: 'Раздел', width: 'w-48', wrap: true,
      cell: ({ work }) => work ? work.section || 'По стройке в целом' : '—' },
    { key: 'volume', label: 'Объём на день', width: 'w-32', align: 'right',
      cell: ({ work }) => work ? quantity(work.volume, work.unit) : '—' },
    { key: 'state', label: 'Состояние строки', width: 'w-44', wrap: true,
      cell: ({ work }) => work && <PersonalState row={work} /> },
    { key: 'actions', label: 'Действия', width: 'w-52', cell: ({ first, worker, work }) => <div className="flex items-center justify-between gap-1">
      {first && <AddWork worker={worker} add={actions.add} />}
      {work && <div className="ml-auto"><WorkMenu row={work} actions={actions} /></div>}
    </div> },
  ];
  return <>
    <div className="hidden lg:block"><DataGrid rows={rows} columns={columns} rowKey={row => row.id} density="compact" /></div>
    <div className="lg:hidden"><EmployeeCards groups={groups} actions={actions} /></div>
  </>;
}

export function WorkerBoard({ variant, rows, actions }: { variant: Variant; rows: Row[]; actions: Actions }) {
  const groups = workers.map(worker => ({ worker, rows: rows.filter(row => row.employee === worker.id) }));
  return <section aria-labelledby="work62-workers" className="grid gap-2">
    <h2 id="work62-workers" className="text-title-medium">Задания монтажников</h2>
    {variant === 'a' ? <DayTable groups={groups} actions={actions} />
      : variant === 'b' ? <EmployeeDetails groups={groups} actions={actions} />
        : <EmployeeCards groups={groups} actions={actions} />}
  </section>;
}

export function OwnSiteCard({ name, date, rows }: { name: string; date: string; rows: Row[] }) {
  return <Card variant="outlined" icon={Apartment} title={<span className="flex flex-wrap items-baseline gap-x-3">
    <span>{name}</span><span className="text-label-medium text-on-surface-variant">{date}</span>
  </span>} flush>
    <RowList rows={rows} />
  </Card>;
}
