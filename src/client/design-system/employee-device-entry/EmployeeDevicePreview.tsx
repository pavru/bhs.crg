import { useState } from 'react';
import { Button, LinkButton } from '@/shared/ui/Button';
import { Divider } from '@/shared/ui/Divider';
import { Icon } from '@/shared/ui/Icon';
import { Group, LinkIcon, Person as PersonIcon } from '@/shared/ui/icons';
import { LIST_CONTAINER, ListItem } from '@/shared/ui/ListItem';
import { RowActionsMenu } from '@/shared/ui/RowActionsMenu';
import { Select, SelectItem } from '@/shared/ui/Select';
import { SideSheet } from '@/shared/ui/SideSheet';
import { StatusText } from '@/shared/ui/StatusText';
import { TabPanel, Tabs } from '@/shared/ui/Tabs';
import { TextField } from '@/shared/ui/TextField';
import { DeviceWorkspace } from './DeviceWorkspace';
import { initialDevices, people, sites, type Person, type Scenario } from './examples';

type Variant = 'block' | 'tab' | 'panel';
type Role = 'manager' | 'admin' | 'assignments' | 'reader' | 'work-off';
type Entry = 'employees' | 'assignments';

const variants = {
  block: 'А · Блок в карточке',
  tab: 'Б · Вкладка',
  panel: 'В · Боковая панель',
};
const roles = {
  manager: 'Менеджер проекта',
  admin: 'Администратор · все стройки',
  assignments: 'Менеджер · только назначения',
  reader: 'Читатель справочника',
  'work-off': 'Work выключен',
};
const scenarios = {
  usual: 'Обычная работа',
  loading: 'Загрузка устройств',
  failure: 'Ошибка чтения',
  conflict: 'Устаревшая версия при отзыве',
  'access-lost': 'Потеря доступа к устройствам',
};

function Profile({ person }: { person: Person }) {
  return <div className="space-y-4">
    <dl className="grid grid-cols-[auto_1fr] gap-x-6 gap-y-2 text-body-medium">
      <dt className="text-on-surface-variant">Табельный номер</dt><dd>{person.number}</dd>
      <dt className="text-on-surface-variant">Принят с</dt><dd>18.05.2024</dd>
    </dl>
    <Divider />
    <section aria-label="Учётная запись">
      <h3 className="text-title-medium">Учётная запись</h3>
      <p className="text-body-medium text-on-surface-variant">{person.account}</p>
    </section>
  </div>;
}

function Workspace({ role, scenario, variant }: { role: Role; scenario: Scenario; variant: Variant }) {
  const hasDirectory = role !== 'assignments';
  const canManage = role === 'manager' || role === 'admin' || role === 'assignments';
  const admin = role === 'admin';
  const [entry, setEntry] = useState<Entry>(hasDirectory ? 'employees' : 'assignments');
  const [site, setSite] = useState<string>(sites[0].id);
  const [query, setQuery] = useState('');
  const [employeeId, setEmployeeId] = useState(people[0].id);
  const [open, setOpen] = useState(false);
  const [devices, setDevices] = useState(initialDevices);

  const person = people.find(item => item.id === employeeId) ?? people[0];
  const assignments = entry === 'assignments';
  const eligible = admin || person.managed;
  const siteName = sites.find(item => item.id === site)?.name;
  const directoryRows = people.filter(item => `${item.name} ${item.number}`.toLowerCase().includes(query.trim().toLowerCase()));
  const assignmentRows = people.filter(item => item.sites.includes(site));
  const selectPerson = (id: string, showDevices = false) => { setEmployeeId(id); setOpen(showDevices); };
  const selectEntry = (next: Entry) => { setEntry(next); selectPerson(people[0].id); };
  const closeDevices = () => setOpen(false);
  const details = <DeviceWorkspace key={person.id} person={person} devices={devices[person.id] ?? []} scenario={scenario}
    allowed={eligible} onChange={next => setDevices(current => ({ ...current, [person.id]: next }))}
    onClose={assignments || variant === 'block' ? closeDevices : undefined} />;

  return <div className="overflow-hidden rounded-lg border border-outline-variant bg-surface">
    <header className="flex flex-wrap items-end justify-between gap-4 border-b border-outline-variant px-4 py-4 sm:px-6">
      <div>
        <p className="text-label-large text-on-surface-variant">{assignments ? 'Учёт работ / Эта стройка' : 'Данные'}</p>
        <h2 className="text-headline-small">{assignments ? 'Назначения' : 'Сотрудники'}</h2>
      </div>
      {(hasDirectory && role !== 'work-off') && <nav aria-label="Вход в управление" className="flex flex-wrap gap-1">
        <Button variant={!assignments ? 'tonal' : 'text'} aria-current={!assignments ? 'page' : undefined}
          icon={<Icon icon={PersonIcon} size={18} aria-hidden />} onClick={() => selectEntry('employees')}>Сотрудники</Button>
        <Button variant={assignments ? 'tonal' : 'text'} aria-current={assignments ? 'page' : undefined}
          icon={<Icon icon={Group} size={18} aria-hidden />} onClick={() => selectEntry('assignments')}>Назначения</Button>
      </nav>}
    </header>
    {assignments ? <div className="space-y-4 p-4 sm:p-6">
      <div className="max-w-80">
        <Select label="Стройка" value={site} onValueChange={value => {
          setSite(value);
          selectPerson(people.find(item => item.sites.includes(value))?.id ?? people[0].id);
        }}>
          {sites.map(item => <SelectItem key={item.id} value={item.id}>{item.name}</SelectItem>)}
        </Select>
      </div>
      <div className={LIST_CONTAINER} aria-label={`Назначения · ${siteName}`}>
        {assignmentRows.map(item => <ListItem key={item.id} passive headline={item.name}
          supporting={`Таб. № ${item.number} · Монтажник`}
          action={canManage && (admin || item.managed) ? <RowActionsMenu ariaLabel={`Действия назначения: ${item.name}`}
            actions={[{ key: 'devices', label: 'Открыть устройства', onSelect: () => selectPerson(item.id, true) }]} /> : undefined} />)}
      </div>
      {open && <section aria-label="Полевые устройства из назначения" className="space-y-4 border-t border-outline-variant pt-4">
        <h3 className="text-title-large">{person.name} · Полевые устройства</h3>
        {details}
      </section>}
    </div> : <div className="flex min-h-100 flex-col md:flex-row">
      <aside aria-label="Список сотрудников" className={`w-full shrink-0 border-b border-outline-variant md:w-56 md:border-b-0 md:border-r lg:w-64 ${open && variant === 'panel' ? 'md:hidden lg:block' : ''}`}>
        <div className="p-3"><TextField label="Поиск сотрудников" hint="По имени или табельному номеру" value={query} onChange={event => setQuery(event.target.value)} /></div>
        <div className={LIST_CONTAINER}>
          {directoryRows.map(item => <ListItem key={item.id} headline={item.name}
            supporting={`Таб. № ${item.number}${item.archived ? ' · В архиве' : ''}`}
            selected={item.id === person.id} onClick={() => selectPerson(item.id)} />)}
          {directoryRows.length === 0 && <p className="p-4 text-body-medium">Сотрудники не найдены.</p>}
        </div>
      </aside>

      <section aria-label="Карточка сотрудника" className="min-w-0 flex-1">
        <header className="flex flex-wrap items-start justify-between gap-3 px-4 py-4 sm:px-6">
          <div className="space-y-1">
            <h2 className="text-title-large">{person.name}</h2>
            <p className="text-body-small text-on-surface-variant">Таб. № {person.number}</p>
            {person.archived && <StatusText>В архиве</StatusText>}
          </div>
          {variant === 'panel' && canManage && <Button variant="tonal" aria-expanded={open}
            icon={<Icon icon={LinkIcon} size={18} aria-hidden />} onClick={() => setOpen(!open)}>Открыть устройства</Button>}
        </header>
        {variant === 'tab' && canManage ? <>
          <Tabs id="employee-preview-tabs" aria-label="Карточка сотрудника"
            className="px-4 sm:px-6"
            items={[{ value: 'profile', label: 'Сведения' }, { value: 'devices', label: 'Полевые устройства' }]}
            value={open ? 'devices' : 'profile'} onChange={value => setOpen(value === 'devices')} />
          <TabPanel id="employee-preview-tabs" value={open ? 'devices' : 'profile'} className="p-4 sm:p-6">
            {open ? details : <Profile person={person} />}
          </TabPanel>
        </> : <div className="space-y-5 border-t border-outline-variant p-4 sm:p-6">
          <Profile person={person} />
          {variant === 'block' && canManage && <>
            <Divider />
            <section aria-label="Полевые устройства" className="space-y-3">
              <div className="flex flex-wrap items-center justify-between gap-2">
                <h3 className="text-title-medium">Полевые устройства</h3>
                {!open && <Button variant="tonal" onClick={() => setOpen(true)}>Открыть устройства</Button>}
              </div>
              {open && details}
            </section>
          </>}
        </div>}
      </section>

      {variant === 'panel' && canManage && <SideSheet variant="standard" open={open} onClose={closeDevices}
        title="Полевые устройства" closeLabel="Закрыть панель устройств" focusKey={person.id}>
        <p className="mb-4 text-body-medium text-on-surface-variant">{person.name} · таб. № {person.number}</p>
        {details}
      </SideSheet>}
    </div>}
  </div>;
}

export function EmployeeDevicePreview({ variant }: { variant: Variant }) {
  const [role, setRole] = useState<Role>('manager');
  const [scenario, setScenario] = useState<Scenario>('usual');
  const theme = document.documentElement.dataset.theme === 'dark' ? 'dark' : 'light';
  return <main className="mx-auto max-w-7xl space-y-4 p-3 sm:p-6">
    <header className="flex flex-wrap justify-between gap-3">
      <div>
        <h1 className="text-headline-small">{variants[variant]}</h1>
        <p className="text-body-small text-on-surface-variant">Интерактивный макет · демонстрационные данные</p>
      </div>
      <nav aria-label="Варианты макета" className="flex flex-wrap gap-1">
        {(Object.keys(variants) as Variant[]).map(item => <LinkButton key={item} variant={item === variant ? 'tonal' : 'text'}
          aria-current={item === variant ? 'page' : undefined} href={`?page=${item}&theme=${theme}`}>{variants[item]}</LinkButton>)}
      </nav>
    </header>
    <div className="grid gap-3 sm:grid-cols-2">
      <Select label="Роль в макете" value={role} onValueChange={value => setRole(value as Role)}>
        {Object.entries(roles).map(([id, label]) => <SelectItem key={id} value={id}>{label}</SelectItem>)}
      </Select>
      <Select label="Состояние в макете" value={scenario} onValueChange={value => setScenario(value as Scenario)}>
        {Object.entries(scenarios).map(([id, label]) => <SelectItem key={id} value={id}>{label}</SelectItem>)}
      </Select>
    </div>
    <Workspace key={`${role}:${scenario}`} role={role} scenario={scenario} variant={variant} />
  </main>;
}
