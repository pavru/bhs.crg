import { useState } from 'react';
import { useSearchParams } from 'react-router';
import { useAccess } from '@/shared/api/access';
import { useDailyAssignment, useDailyAssignmentSites, useDailyAssignmentWrites,
  type AssignmentEmployee, type AssignmentRow, type DailyAssignment } from '@/shared/api/dailyAssignments';
import { Banner } from '@/shared/ui/Banner';
import { Button } from '@/shared/ui/Button';
import { Card } from '@/shared/ui/Card';
import { DateField } from '@/shared/ui/DateField';
import { EmptyState } from '@/shared/ui/EmptyState';
import { Icon } from '@/shared/ui/Icon';
import { Add, Engineering } from '@/shared/ui/icons';
import { ListDetailShell } from '@/shared/ui/ListDetailShell';
import { useListDetailView } from '@/shared/ui/listDetailView';
import { LIST_CONTAINER, ListItem } from '@/shared/ui/ListItem';
import { PageHeader } from '@/shared/ui/PageHeader';
import { Select, SelectItem } from '@/shared/ui/Select';
import { apiError, isConflict } from '@/shared/utils/apiError';
import { AssignmentEditor } from './AssignmentEditor';
import { ExtraAssignmentDay } from './ExtraAssignmentDay';
import { NonProjectOffice } from '../nonproject/NonProjectOffice';
import { AssignmentBalances, AssignmentRows } from './AssignmentRows';

function nextDay(today: string) {
  const date = new Date(`${today}T00:00:00Z`);
  date.setUTCDate(date.getUTCDate() + 1);
  return date.toISOString().slice(0, 10);
}

export function DailyAssignmentsPage() {
  const [params, setParams] = useSearchParams();
  const { data: access } = useAccess();
  const canSchedule = access?.permissions?.includes('work.assignment.edit') === true;
  const canExtra = canSchedule || access?.permissions?.includes('work.dailyassignment.all') === true;
  const extra = canExtra && (!canSchedule || params.get('view') === 'extra');
  const canNonProject = access?.permissions?.includes('work.nonproject.assign') === true;
  const nonProject = canNonProject && (!canExtra || params.get('view') === 'nonproject');
  const requestedSite = params.get('site');
  const date = params.get('date') ?? '';
  const sites = useDailyAssignmentSites(extra);
  const choices = sites.data ?? [];
  const site = requestedSite ? choices.find(option => option.id === requestedSite) : choices[0];
  const assignment = useDailyAssignment(site?.id ?? '', date, extra);
  const [choosingTomorrow, setChoosingTomorrow] = useState(false);
  const Day = extra ? ExtraAssignmentDay : AssignmentDay;

  function chooseDay(value: string) {
    setParams(previous => {
      const next = new URLSearchParams(previous);
      if (value) next.set('date', value);
      else next.delete('date');
      return next;
    });
  }

  async function chooseTomorrow() {
    if (!site || choosingTomorrow) return;
    setChoosingTomorrow(true);
    try {
      const refreshed = await sites.refetch();
      const today = refreshed.isSuccess && refreshed.data.find(option => option.id === site.id)?.today;
      if (today) chooseDay(nextDay(today));
    } finally {
      setChoosingTomorrow(false);
    }
  }

  return <div className="h-full min-w-0 overflow-auto px-4 py-4 md:px-6">
    <div className="mx-auto grid max-w-7xl gap-4">
      <PageHeader title={nonProject ? 'Внепроектные задания' : extra ? 'Дополнительные задания' : 'Дневные задания'} />
      {(canSchedule || canExtra && canNonProject) && <div role="group" aria-label="Вид заданий" className="flex flex-wrap gap-2">
        <Button variant={extra && !nonProject ? 'tonal' : 'text'} aria-pressed={extra && !nonProject}
          onClick={() => setParams(previous => { const next = new URLSearchParams(previous); next.set('view', 'extra'); return next; })}>
          Дополнительные задания
        </Button>
        {canSchedule && <Button variant={extra || nonProject ? 'text' : 'tonal'} aria-pressed={!extra && !nonProject}
          onClick={() => setParams(previous => { const next = new URLSearchParams(previous); next.delete('view'); return next; })}>
          Дневные задания
        </Button>}
        {canNonProject && <Button variant={nonProject ? 'tonal' : 'text'} aria-pressed={nonProject}
          onClick={() => setParams(previous => { const next = new URLSearchParams(previous); next.set('view', 'nonproject'); return next; })}>
          Внепроектные задания
        </Button>}
      </div>}
      {nonProject ? <NonProjectOffice date={date} onDate={chooseDay} /> : sites.isError ? <Banner tone="error" actions={[{ label: 'Повторить', onClick: () => void sites.refetch() }]}>
        {apiError(sites.error, 'Не удалось загрузить стройки.')}
      </Banner> : sites.isPending ? <p role="status" className="text-body-medium">Загружаем стройки…</p>
        : !choices.length ? <EmptyState icon={<Icon icon={Engineering} size={24} />} title="Нет строек для управления заданиями" /> : <>
          <div className="grid items-end gap-3 rounded-lg bg-surface-container-low p-3 lg:grid-cols-[minmax(12rem,1fr)_auto]">
            <div className="grid gap-1">
              <span aria-hidden className="text-label-medium text-on-surface-variant">Стройка</span>
              <Select label="Стройка" density="dense" value={site?.id} placeholder="Выберите стройку"
                disabled={choosingTomorrow} onValueChange={value => {
                  const next = new URLSearchParams(params);
                  next.set('site', value);
                  setParams(next);
                }}>
                {choices.map(option => <SelectItem key={option.id} value={option.id}>{option.name}</SelectItem>)}
              </Select>
            </div>
            {site && <div className="grid gap-1">
              <span aria-hidden className="text-label-medium text-on-surface-variant">Дата задания</span>
              <div className="flex flex-wrap gap-2">
                <div className="w-44"><DateField label="Дата задания" density="dense" value={date || assignment.data?.date || site.today}
                  today={site.today} disabled={choosingTomorrow} onChange={chooseDay} /></div>
                <Button variant={!date ? 'tonal' : 'text'} aria-pressed={!date} disabled={choosingTomorrow}
                  onClick={() => chooseDay('')}>Сегодня</Button>
                <Button variant={date === nextDay(site.today) ? 'tonal' : 'text'} aria-pressed={date === nextDay(site.today)}
                  loading={choosingTomorrow} onClick={() => void chooseTomorrow()}>Завтра</Button>
              </div>
            </div>}
          </div>
          {!site ? <Banner tone="error">Стройка недоступна для управления заданиями.</Banner>
            : assignment.isError ? <Banner tone="error" actions={[{ label: 'Повторить', onClick: () => void assignment.refetch() }]}>
              {apiError(assignment.error, 'Не удалось загрузить задания.')}
            </Banner> : assignment.data ? <Day key={`${site.id}:${assignment.data.date}`} assignment={assignment.data} />
              : <p role="status" className="text-body-medium">Загружаем задания…</p>}
        </>}
    </div>
  </div>;
}

function AssignmentDay({ assignment }: { assignment: DailyAssignment }) {
  const { constructionId, date, employees, source, workBalances } = assignment;
  const [employeeId, setEmployeeId] = useState(employees[0]?.employeeId);
  const view = useListDetailView();
  const [editor, setEditor] = useState<{ employeeId: string; row?: AssignmentRow }>();
  const [problem, setProblem] = useState('');
  const writes = useDailyAssignmentWrites(constructionId);
  const selected = employees.find(person => person.employeeId === employeeId) ?? employees[0];
  const editingEmployee = employees.find(person => person.employeeId === editor?.employeeId);
  const latest = editor?.row && editingEmployee?.items.find(row =>
    editor.row?.id ? editor.row.id === row.id : editor.row?.scheduleWorkId === row.scheduleWorkId);
  const busy = writes.source.isPending || writes.change.isPending || writes.create.isPending;

  async function run(action: () => Promise<unknown>) {
    setProblem('');
    try { await action(); }
    catch (error) {
      if (isConflict(error)) await writes.refresh();
      setProblem(apiError(error, 'Не удалось сохранить задание.'));
    }
  }

  return <>
    {problem && <Banner tone="error" actions={[{ label: 'Закрыть', onClick: () => setProblem('') }]}>{problem}</Banner>}
    {source && <SourceSelector source={source} busy={busy} save={id =>
      void run(() => writes.source.mutateAsync({ id, version: source.version }))} />}
    <AssignmentBalances balances={workBalances ?? []} />
    <section aria-labelledby="daily-assignment-workers" className="grid gap-2">
      <h2 id="daily-assignment-workers" className="text-title-medium">Задания монтажников</h2>
      {selected ? <ListDetailShell title="Сотрудники" view={view} embedded navWidth="w-64" backLabel="К сотрудникам"
        nav={<Card title="Сотрудники" flush>
          <div className={`${LIST_CONTAINER} divide-y divide-outline-variant`}>
            {employees.map(person => <ListItem key={person.employeeId} headline={person.name}
              supporting={employeeSummary(person)} selected={person.employeeId === selected.employeeId}
              onClick={() => { setEmployeeId(person.employeeId); view.showDetail(); }} />)}
          </div>
        </Card>}
        detail={<div className="w-full @2xl/ld:pl-3">
          <Card title={selected.name} flush actions={selected.assigned && <Button variant="text"
            icon={<Icon icon={Add} size={18} aria-hidden />} disabled={busy}
            onClick={() => setEditor({ employeeId: selected.employeeId })}>Добавить работу</Button>}>
            <AssignmentRows rows={selected.items} busy={busy}
              onEdit={row => setEditor({ employeeId: selected.employeeId, row })}
              onToggle={row => void run(() => writes.change.mutateAsync({
                row, employee: selected.employeeId, date, plannedVolume: row.plannedVolume ?? null, excluded: !row.excluded,
              }))} />
          </Card>
        </div>} /> : <EmptyState icon={<Icon icon={Engineering} size={24} />} title="На эту дату нет назначенных монтажников" />}
    </section>
    {editor && editingEmployee && <AssignmentEditor assignment={assignment} employee={editingEmployee} row={editor.row}
      latest={latest} refresh={writes.refresh} onClose={() => setEditor(undefined)}
      create={draft => writes.create.mutateAsync({ ...draft, employee: editor.employeeId, date })}
      change={(row, volume) => writes.change.mutateAsync({ row, employee: editor.employeeId,
        date, plannedVolume: volume, excluded: row.excluded })} />}
  </>;
}

const sourceMessages: Record<Exclude<NonNullable<DailyAssignment['source']>['state'], 'ready'>, string> = {
  choose: 'Выберите один график для автоподстановки. Ручные задания доступны.',
  empty: 'У стройки нет графика. Ручные задания доступны.',
  missing: 'Выбранный график недоступен. Ручные и сохранённые задания доступны.',
  hidden: 'График недоступен. Ручные и сохранённые задания доступны.',
  'not-connected': 'Plan выключен. Доступны ручные задания.',
};

function SourceSelector({ source, busy, save }: {
  source: NonNullable<DailyAssignment['source']>; busy: boolean; save: (id: string) => void;
}) {
  const [draft, setDraft] = useState<{ id: string; version: string }>();
  const selected = draft?.version === source.version ? draft.id : source.scheduleId ?? undefined;
  return <section aria-label="Источник заданий" className="grid gap-2">
    {source.state !== 'ready' && <Banner tone="info">{sourceMessages[source.state]}</Banner>}
    {!!source.options.length && <div className="flex flex-wrap items-end gap-2">
      <div className="grid w-full max-w-sm gap-1">
        <span aria-hidden className="text-label-medium text-on-surface-variant">Источник заданий</span>
        <Select label="Источник заданий" density="dense" value={selected} placeholder="Выберите график" disabled={busy}
          onValueChange={id => setDraft({ id, version: source.version })}>
          {source.options.map(option => <SelectItem key={option.id} value={option.id}>{option.name}</SelectItem>)}
        </Select>
      </div>
      {selected && selected !== source.configuredId && <Button variant="tonal" disabled={busy}
        onClick={() => save(selected)}>Сохранить источник</Button>}
    </div>}
  </section>;
}

function employeeSummary(employee: AssignmentEmployee) {
  const count = employee.items.filter(row => !row.excluded).length;
  if (!employee.assigned) return 'Нет назначения на дату';
  return count ? `Работ: ${count}` : 'Нет работ';
}
