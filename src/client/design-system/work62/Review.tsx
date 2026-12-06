import { useState, type ReactNode } from 'react';
import { formatDatePrecise } from '@/shared/format/format';
import { Banner } from '@/shared/ui/Banner';
import { Button } from '@/shared/ui/Button';
import { DateField } from '@/shared/ui/DateField';
import { Icon } from '@/shared/ui/Icon';
import { Assignment, Engineering } from '@/shared/ui/icons';
import { PageHeader } from '@/shared/ui/PageHeader';
import { SegmentedButton } from '@/shared/ui/SegmentedButton';
import { Select, SelectItem } from '@/shared/ui/Select';
import { ThemeToggle } from '@/shared/ui/ThemeToggle';
import { AssignmentDialog } from './AssignmentDialog';
import { OwnSiteCard, WorkBalances, WorkerBoard } from './Boards';
import { balancesFor, nextDay, rowsFor, scenarios, schedules, sites, variants, workers,
  type Row, type Scenario, type Site, type Variant, type Worker } from './sample';

type Role = 'manager' | 'installer';
const roles = [
  { value: 'manager', label: 'Менеджер' },
  { value: 'installer', label: 'Монтажник' },
] as const;
const catalog = './?section=mockups&project=work-62-daily-assignment-web';

function remember(key: string, value: string) {
  const url = new URL(location.href);
  url.searchParams.set(key, value);
  history.replaceState(history.state, '', url);
}

function Filter({ label, children }: { label: string; children: ReactNode }) {
  return <div className="grid min-w-0 gap-1">
    <span aria-hidden className="text-label-medium text-on-surface-variant">{label}</span>
    {children}
  </div>;
}

function Choice<T extends string>({ label, value, options, onChange }: {
  label: string; value: T; options: readonly { value: T; label: string }[]; onChange: (value: T) => void;
}) {
  return <Select label={label} value={value} density="dense" onValueChange={raw => {
    const option = options.find(item => item.value === raw);
    if (option) onChange(option.value);
  }}>
    {options.map(item => <SelectItem key={item.value} value={item.value}>{item.label}</SelectItem>)}
  </Select>;
}

function SourcePicker({ current, save }: { current: string; save: (id: string) => void }) {
  const [picked, setPicked] = useState(current);
  return <div className="flex items-end gap-2">
    <div className="min-w-0 flex-1">
      <Select label="Источник заданий" value={picked || undefined} placeholder="Выберите график"
        density="dense" onValueChange={setPicked}>
        {schedules.map(schedule => <SelectItem key={schedule.id} value={schedule.id}>{schedule.name}</SelectItem>)}
      </Select>
    </div>
    {picked && picked !== current && <Button variant="tonal" onClick={() => save(picked)}>Сохранить</Button>}
  </div>;
}

function SiteSchedule({ scenario, siteSchedule, onChange }: {
  scenario: Scenario; siteSchedule: string; onChange: (id: string) => void;
}) {
  if (scenario === 'manual') {
    return <p className="self-end pb-2 text-body-medium text-on-surface-variant">
      Plan выключен. Доступны ручные задания.
    </p>;
  }
  return <SourcePicker current={siteSchedule} save={onChange} />;
}

function Demo({ role, variant, scenario }: { role: Role; variant: Variant; scenario: Scenario }) {
  const [siteId, setSiteId] = useState(sites[0].id);
  const [day, setDay] = useState('tomorrow');
  const [ownDay, setOwnDay] = useState('');
  const [sources, setSources] = useState<Record<string, string>>({});
  const [changes, setChanges] = useState<Record<string, Row[]>>({});
  const [editor, setEditor] = useState<{ worker: Worker; row?: Row }>();
  const [notice, setNotice] = useState('');

  const site = sites.find(item => item.id === siteId) ?? sites[0];
  const selectedDate = day === 'today' ? site.today : day === 'tomorrow' ? nextDay(site.today) : day;
  const dateLabel = formatDatePrecise(selectedDate);
  const sourceFor = (target: Site) => scenario === 'manual' ? '' : (sources[target.id]
    ?? (scenario === 'assigned' ? (target.id === 'sever' ? 'alternative' : 'main') : ''));
  const source = sourceFor(site);
  const key = `${site.id}:${selectedDate}`;
  const visibleRows = (target: Site, date: string) => {
    const edited = changes[`${target.id}:${date}`] ?? [];
    return rowsFor(target, sourceFor(target), date).filter(row => !edited.some(change => change.id === row.id)).concat(edited);
  };
  function storeRow(row: Row, message: string) {
    setChanges(previous => ({
      ...previous,
      [key]: [...(previous[key] ?? []).filter(saved => saved.id !== row.id), row],
    }));
    setNotice(message);
  }

  if (role === 'installer') {
    return <main className="mx-auto grid max-w-3xl gap-4 px-4 py-5 sm:px-6">
      <PageHeader title="Мои задания" subtitle="Алексей Иванов" icon={<Icon icon={Assignment} size={24} aria-hidden />} />
      <div className="flex flex-wrap items-end gap-2">
        <Button variant={ownDay ? 'outlined' : 'tonal'} aria-pressed={!ownDay} onClick={() => setOwnDay('')}>Сегодня</Button>
        <div className="w-44"><DateField label="Выбрать дату" density="dense" value={ownDay} onChange={setOwnDay} /></div>
      </div>
      {sites.map(target => {
        const date = ownDay || target.today;
        const rows = visibleRows(target, date).filter(row => row.employee === 'ivanov' && row.state !== 'excluded');
        return <OwnSiteCard key={target.id} name={target.name} date={formatDatePrecise(date)} rows={rows} />;
      })}
    </main>;
  }

  return <main className="mx-auto grid max-w-7xl min-w-0 gap-4 px-4 py-5 md:px-6">
    <PageHeader title="Дневные задания" icon={<Icon icon={Engineering} size={24} aria-hidden />} />
    <section aria-label="Стройка, дата и источник" className="grid min-w-0 items-end gap-3 rounded-lg bg-surface-container-low p-3 md:p-4 lg:grid-cols-[minmax(12rem,1fr)_auto_minmax(17rem,1.35fr)]">
      <Filter label="Стройка">
        <Select label="Стройка" value={siteId} density="dense" onValueChange={next => { setSiteId(next); setNotice(''); }}>
          {sites.map(item => <SelectItem key={item.id} value={item.id}>{item.name}</SelectItem>)}
        </Select>
      </Filter>
      <Filter label="Дата задания">
        <div className="flex flex-wrap items-end gap-2">
          <div className="w-44"><DateField label="Дата задания" density="dense" value={selectedDate} today={site.today} onChange={value => {
            if (value) setDay(value);
          }} /></div>
          <Button variant={day === 'today' ? 'tonal' : 'text'} aria-pressed={day === 'today'} onClick={() => setDay('today')}>Сегодня</Button>
          <Button variant={day === 'tomorrow' ? 'tonal' : 'text'} aria-pressed={day === 'tomorrow'} onClick={() => setDay('tomorrow')}>Завтра</Button>
        </div>
      </Filter>
      <Filter label="Источник заданий">
        <SiteSchedule key={site.id} scenario={scenario} siteSchedule={source} onChange={id => {
          setSources(previous => ({ ...previous, [site.id]: id }));
          setNotice('Источник заданий сохранён.');
        }} />
      </Filter>
    </section>
    {notice && <Banner tone="success" actions={[{ label: 'Закрыть', onClick: () => setNotice('') }]}>{notice}</Banner>}
    {!source && scenario !== 'manual' && <Banner tone="info">Выберите один график для автоподстановки. Ручные задания доступны.</Banner>}
    <WorkBalances balances={balancesFor(site, source)} />
    <WorkerBoard variant={variant} rows={visibleRows(site, selectedDate)} actions={{
      add: worker => setEditor({ worker }),
      edit: row => {
        const worker = workers.find(item => item.id === row.employee);
        if (worker) setEditor({ worker, row });
      },
      toggle: row => {
        if (row.state === 'excluded') {
          storeRow({ ...row, state: row.stateBeforeExclusion ?? 'assigned' }, 'Работа возвращена в задание.');
        } else {
          storeRow({ ...row, state: 'excluded', stateBeforeExclusion: row.state }, `Работа снята на ${dateLabel}.`);
        }
      },
    }} />
    {editor && <AssignmentDialog site={site} date={dateLabel} {...editor}
      onClose={() => setEditor(undefined)} save={row => {
        storeRow(row, editor.row ? 'Дневной объём сохранён.' : 'Работа добавлена в задание.');
        setEditor(undefined);
      }} />}
  </main>;
}

export function Review({ params }: { params: URLSearchParams }) {
  const [variant, setVariant] = useState<Variant>(() => variants.find(item => item.value === params.get('page'))?.value ?? 'a');
  const [scenario, setScenario] = useState<Scenario>(() => scenarios.find(item => item.value === params.get('scenario'))?.value ?? 'assigned');
  const [role, setRole] = useState<Role>(() => params.get('role') === 'installer' ? 'installer' : 'manager');
  const [reset, setReset] = useState(0);

  return <>
    <header className="border-b border-outline-variant bg-surface">
      <div className="mx-auto grid max-w-7xl gap-3 px-4 py-3 md:px-6">
        <div className="flex flex-wrap items-center justify-between gap-2">
          <a className="focus-ring text-title-medium text-primary" href={catalog}>BHS.CRG UI</a>
          <div className="flex flex-wrap items-center gap-2">
            <Button onClick={() => setReset(value => value + 1)}>Сбросить пример</Button>
            <div className="w-36"><ThemeToggle label="Тема макета" /></div>
          </div>
        </div>
        <div className="grid min-w-0 items-end gap-2 sm:grid-cols-2 lg:grid-cols-[minmax(0,1.1fr)_minmax(0,1fr)_auto]">
          <Choice label="Вариант" options={variants} value={variant} onChange={next => { setVariant(next); remember('page', next); }} />
          <Choice label="Сценарий" options={scenarios} value={scenario} onChange={next => { setScenario(next); remember('scenario', next); }} />
          <SegmentedButton aria-label="Роль макета" items={[...roles]} value={role} onChange={next => {
            setRole(next);
            remember('role', next);
          }} />
        </div>
      </div>
    </header>
    <Demo key={`${scenario}:${reset}`} role={role} variant={variant} scenario={scenario} />
  </>;
}
