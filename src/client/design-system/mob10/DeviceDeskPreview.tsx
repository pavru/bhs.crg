import { useState } from 'react';
import { Banner } from '@/shared/ui/Banner';
import { Button } from '@/shared/ui/Button';
import { ListItem } from '@/shared/ui/ListItem';
import { Select, SelectItem } from '@/shared/ui/Select';
import { InviteDialog, RevokeDialog } from './DeviceDialogs';

const variants = {
  a: 'А · Карточка из назначений',
  b: 'Б · Рабочее место устройств',
  c: 'В · Устройства из сводки',
};
type Variant = keyof typeof variants;

const employees = [
  { id: 'kim', name: 'Андрей Ким', site: 'РП «Восточная»', devices: ['7B2E', '39AC'] },
  { id: 'orlova', name: 'Елена Орлова', site: 'Склад «Северный»', devices: ['8D52'] },
];

function Details({ id, observation, revoked }: { id: string; observation: string; revoked?: string }) {
  const known = observation !== 'unknown';
  const old = observation === 'old';
  const zero = observation === 'zero';
  const fields = [
    ['Версия сборки приложения', known ? '23' : 'Не получена'],
    ['Последняя синхронизация · сервер', known ? (old ? '29.11.2026, 16:42:18' : '30.11.2026, 10:31:14') : 'Контакт не зарегистрирован'],
    ['Ожидают отправки', known ? (zero ? '0 · подтверждено устройством' : '2 отчёта') : 'Неизвестно'],
    ['Самый старый отчёт', known && !zero ? (old ? '27.11.2026 · 3 дня' : '29.11.2026 · 1 день') : '—'],
    ['Очередь измерена · телефон', known ? (old ? '29.11.2026, 16:41:52' : '30.11.2026, 10:31:06') : 'Замеров ещё нет'],
  ];
  return <section className="space-y-3" aria-label={`Устройство ${id}`}>
    <div>
      <h3 className="text-title-medium">Устройство · {id}</h3>
      <p className="text-label-large text-on-surface-variant">{revoked ? `Отозвано · ${revoked}` : 'Допуск действует'} · версия записи {revoked ? '19' : '18'}</p>
    </div>
    {old && <Banner tone="warning">Сведения об очереди устарели. Показано последнее измерение телефона.</Banner>}
    <dl className="grid gap-3 sm:grid-cols-2">
      {fields.map(([label, value]) => <div key={label}>
        <dt className="text-label-medium text-on-surface-variant">{label}</dt>
        <dd className="text-body-medium">{value}</dd>
      </div>)}
    </dl>
  </section>;
}

function Workspace({ variant, role, scenario }: { variant: Variant; role: string; scenario: string }) {
  const [employeeId, setEmployeeId] = useState('kim');
  const [selected, setSelected] = useState('7B2E');
  const [expanded, setExpanded] = useState(variant === 'b');
  const [exchanged, setExchanged] = useState(false);
  const [action, setAction] = useState<{ kind: 'invite' | 'revoke'; device?: string }>();
  const [revoked, setRevoked] = useState<Record<string, string>>({});
  const [journal, setJournal] = useState<{ employeeId: string; event: string }[]>([]);
  const admin = role === 'admin';
  const mayManage = role !== 'viewer';
  const allowed = admin ? employees : employees.slice(0, 1);
  const employee = allowed.find(item => item.id === employeeId) ?? allowed[0];
  const observationFor = (id?: string) => id !== '7B2E' ? 'unknown'
    : exchanged ? 'zero' : scenario === 'conflict' ? 'old' : scenario;
  const observation = observationFor('7B2E');
  const contactFor = (person: typeof employee) =>
    !person.devices.some(id => observationFor(id) !== 'unknown') ? 'Контакт не зарегистрирован'
      : observation === 'old' ? '29.11.2026, 16:42:18' : '30.11.2026, 10:31:14';
  const record = (event: string) => setJournal(entries => [{ employeeId: employee.id, event }, ...entries]);
  const employeeJournal = journal.filter(entry => entry.employeeId === employee.id);
  const pick = (id: string, device: string) => { setEmployeeId(id); setSelected(device); setExpanded(true); };
  const deviceCards = (variant === 'b' ? [selected] : employee.devices).map(id =>
    <div key={id} className="space-y-4 rounded-md bg-surface-container-low p-4">
      <Details id={id} observation={observationFor(id)} revoked={revoked[id]} />
      {!revoked[id] && <Button variant="outlined" onClick={() => setAction({ kind: 'revoke', device: id })}>Отозвать устройство</Button>}
    </div>);
  const heading = variant === 'a' ? 'Назначения' : variant === 'b' ? 'Устройства' : 'Сводка по сотрудникам';

  return <section className="space-y-5 rounded-lg border border-outline-variant bg-surface p-4 sm:p-6">
    <header>
      <p className="text-label-large text-on-surface-variant">Учёт работ / {variant === 'a' ? 'Стройки' : heading}</p>
      <h2 className="text-headline-small">{heading}</h2>
    </header>
    <div className={variant === 'b' ? 'grid gap-4 lg:grid-cols-[minmax(0,2fr)_minmax(0,3fr)]' : 'space-y-4'}>
      <div className="space-y-2">
        {allowed.map(item => <div key={item.id} className="space-y-2">
          <ListItem headline={item.name} supporting={variant === 'c' ? `${item.site} · Последний контакт: ${contactFor(item)}` : item.site}
            {...(mayManage && variant !== 'a'
              ? { selected: item.id === employee.id && expanded, onClick: () => pick(item.id, item.devices[0]) }
              : { passive: true })} />
          {variant === 'a' && mayManage && <div className="flex flex-wrap gap-2">
            <Button variant="tonal" onClick={() => pick(item.id, item.devices[0])}>Открыть устройства</Button>
            <Button variant="text" onClick={() => location.assign('./mob081.html?page=a')}>Заменить допуск устройства</Button>
          </div>}
        </div>)}
        {variant === 'b' && mayManage && <div className="rounded-md bg-surface-container-low p-2" aria-label="Телефоны сотрудника">
          {employee.devices.map(id => <ListItem key={id} headline={`Устройство · ${id}`}
            supporting={revoked[id] ? 'Отозвано' : 'Допуск действует'} selected={id === selected} onClick={() => setSelected(id)} />)}
        </div>}
      </div>
      {expanded && mayManage && <section className="space-y-4" aria-label="Карточка устройств">
        <header className="flex flex-wrap items-start justify-between gap-2">
          <div><h3 className="text-title-large">{employee.name} · Устройства</h3>
            <p className="text-body-medium text-on-surface-variant">Последний контакт · {contactFor(employee)}</p>
          </div>
          <Button onClick={() => setAction({ kind: 'invite' })}>Пригласить устройство</Button>
        </header>
        {deviceCards}
        {(scenario === 'live' || scenario === 'old') && employee.id === 'kim' && !exchanged && !revoked['7B2E'] &&
          <Button variant="text" onClick={() => setExchanged(true)}>Смоделировать пустой обмен 2 → 0</Button>}
        {variant !== 'a' && <Button variant="text" onClick={() => location.assign('./mob081.html?page=a')}>К замене допуска в назначениях стройки</Button>}
        <section className="space-y-2" aria-label="Журнал устройств">
          <h3 className="text-title-medium">Журнал устройств</h3>
          {employeeJournal.length ? <ul className="space-y-1">{employeeJournal.map(({ event }, index) =>
            <li key={`${employeeJournal.length - index}-${event}`} className="text-body-medium">{event}</li>)}</ul>
            : <p className="text-body-medium text-on-surface-variant">Действий в этом примере пока нет.</p>}
        </section>
      </section>}
    </div>
    {action?.kind === 'invite' && <InviteDialog name={employee.name} onClose={() => setAction(undefined)}
      onIssue={() => record(`${employee.name} · Выдано приглашение`)} />}
    {action?.kind === 'revoke' && action.device && <RevokeDialog stale={scenario === 'conflict'}
      details={<Details id={action.device} observation={observationFor(action.device)} />}
      onClose={() => setAction(undefined)} onRevoke={label => {
        const id = action.device!;
        setRevoked({ ...revoked, [id]: label });
        record(`${employee.name} · Устройство ${id} отозвано · ${label}`);
        setAction(undefined);
      }} />}
  </section>;
}

export function DeviceDeskPreview({ page }: { page: string | null }) {
  const [variant, setVariant] = useState<Variant>(page === 'b' || page === 'c' ? page : 'a');
  const [role, setRole] = useState('manager');
  const [scenario, setScenario] = useState('old');
  return <main className="mx-auto max-w-6xl space-y-4 p-4 sm:p-6">
    <header>
      <h1 className="text-headline-medium">Устройства сотрудника</h1>
      <p className="text-body-medium text-on-surface-variant">Макет на демонстрационных данных</p>
    </header>
    <nav aria-label="Варианты макета" className="flex flex-wrap gap-2">
      {(Object.keys(variants) as Variant[]).map(key => <Button key={key} variant={key === variant ? 'tonal' : 'text'}
        aria-current={key === variant ? 'page' : undefined} onClick={() => setVariant(key)}>{variants[key]}</Button>)}
    </nav>
    <div className="grid gap-3 sm:grid-cols-2">
      <Select label="Роль" value={role} onValueChange={setRole}>
        <SelectItem value="manager">Менеджер без справочника сотрудников</SelectItem>
        <SelectItem value="admin">Администратор</SelectItem>
        <SelectItem value="viewer">Пользователь без права управления устройствами</SelectItem>
      </Select>
      <Select label="Наблюдение" value={scenario} onValueChange={setScenario}>
        <SelectItem value="old">Устаревший замер · 2 отчёта</SelectItem>
        <SelectItem value="zero">Свежий замер · 0 отчётов</SelectItem>
        <SelectItem value="unknown">Замеров ещё нет</SelectItem>
        <SelectItem value="live">Свежий замер · 2 отчёта</SelectItem>
        <SelectItem value="conflict">Версия изменилась перед отзывом</SelectItem>
      </Select>
    </div>
    <Workspace key={`${variant}-${role}-${scenario}`} variant={variant} role={role} scenario={scenario} />
  </main>;
}
