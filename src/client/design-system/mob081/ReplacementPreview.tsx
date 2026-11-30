import { useState } from 'react';
import { Banner } from '@/shared/ui/Banner';
import { Button } from '@/shared/ui/Button';
import { ListItem } from '@/shared/ui/ListItem';
import { Modal, ModalAction, ModalExit, ModalPrimary } from '@/shared/ui/Modal';
import { RadioGroup } from '@/shared/ui/RadioGroup';
import { Select, SelectItem } from '@/shared/ui/Select';
import { TextField } from '@/shared/ui/TextField';

const variants = {
  a: { label: 'А · Назначения стройки', trail: 'Стройки / РП «Восточная» / Назначения', title: 'Назначения' },
  b: { label: 'Б · Карточка сотрудника', trail: 'Данные / Сотрудники', title: 'Сотрудники' },
  c: { label: 'В · Мастер в Work', trail: 'Учёт работ / Сводка', title: 'Учёт работ' },
} as const;

type Variant = keyof typeof variants;
type Role = 'manager' | 'restricted' | 'admin' | 'viewer';
type Scenario = 'normal' | 'lost' | 'expired' | 'stale' | 'response' | 'http' | 'dismissal';
type Result = 'invited' | 'unknown' | 'joined';

const roles: { value: Role; label: string }[] = [
  { value: 'manager', label: 'Менеджер со справочником' },
  { value: 'restricted', label: 'Менеджер без справочника' },
  { value: 'admin', label: 'Администратор' },
  { value: 'viewer', label: 'Пользователь без права замены' },
];

const scenarios: { value: Scenario; label: string }[] = [
  { value: 'normal', label: 'Действующий допуск' },
  { value: 'lost', label: 'Телефон утерян' },
  { value: 'expired', label: 'Срок сессии истёк' },
  { value: 'stale', label: 'Версия допуска изменилась' },
  { value: 'response', label: 'Ответ при выпуске потерян' },
  { value: 'http', label: 'Приглашение по HTTP' },
  { value: 'dismissal', label: 'Отзыв по увольнению' },
];

const employees = [
  { id: 'kim', name: 'Андрей Ким', job: 'Монтажник · таб. № 0142' },
  { id: 'orlova', name: 'Елена Орлова', job: 'Монтажник · таб. № 0186' },
];

function Choice<T extends string>({ label, value, options, onChange }: {
  label: string; value: T; options: { value: T; label: string }[]; onChange: (value: T) => void;
}) {
  return <Select label={label} value={value} onValueChange={value => {
    const option = options.find(item => item.value === value);
    if (option) onChange(option.value);
  }}>
    {options.map(item => <SelectItem key={item.value} value={item.value}>{item.label}</SelectItem>)}
  </Select>;
}

function Mockup({ variant, role, scenario }: { variant: Variant; role: Role; scenario: Scenario }) {
  const [employeeId, setEmployeeId] = useState('kim');
  const [device, setDevice] = useState<string>();
  const [open, setOpen] = useState(false);
  const [step, setStep] = useState(0);
  const [stale, setStale] = useState(false);
  const [refreshed, setRefreshed] = useState(false);
  const [result, setResult] = useState<Result>();
  const [copied, setCopied] = useState(false);
  const employee = employees.find(item => item.id === employeeId)!;
  const denied = role === 'viewer';
  const blocked = scenario === 'dismissal';
  const directoryUnavailable = variant === 'b' && role === 'restricted';
  const status = { lost: 'Отозван по утере', expired: 'Сессия истекла', dismissal: 'Отозван по увольнению' } as const;
  const firstStatus = scenario === 'lost' || scenario === 'expired' || scenario === 'dismissal'
    ? status[scenario] : 'Действует';
  const deviceIds = employeeId === 'kim' ? ['7B2E', '39AC'] : ['8D52', '24CD'];
  const devices = [
    { value: 'previous', label: `Допуск • ${deviceIds[0]}`, description: `Подключён 18 ноября, 08:42 · ${firstStatus}`, disabled: blocked },
    ...blocked ? [] : [{ value: 'second', label: `Допуск • ${deviceIds[1]}`, description: 'Подключён 25 ноября, 13:06 · Действует' }],
  ];
  const selected = devices.find(item => item.value === device);
  const link = `${scenario === 'http' ? 'http' : 'https'}://field.example.invalid/m/join#demo-replacement`;
  const selectEmployee = (id: string) => { setEmployeeId(id); setDevice(undefined); };
  const start = () => { setStep(variant === 'c' ? 0 : 2); setStale(false); setOpen(true); };
  const issue = () => {
    if (scenario === 'stale' && !refreshed) { setStale(true); return; }
    setOpen(false);
    setResult(scenario === 'response' ? 'unknown' : 'invited');
  };
  const advance = () => {
    if (stale) { setStale(false); setRefreshed(true); setStep(1); return; }
    if (step < 2) { setStep(step + 1); return; }
    issue();
  };
  const picker = <RadioGroup label="Прежний допуск" items={devices} value={device} onChange={setDevice} />;
  const employeePicker = <RadioGroup label="Сотрудник" items={employees.map(item => ({
    value: item.id, label: item.name, description: item.job,
  }))} value={employeeId} onChange={selectEmployee} disabled={!!result} />;
  const resultPanel = result && <section aria-label="Итог замены" className="space-y-4 rounded-md border border-outline-variant bg-surface p-4 sm:p-6">
    <h2 className="text-title-large">{result === 'joined' ? 'Новый допуск подключён' : 'Приглашение на замену'}</h2>
    <p className="text-body-medium">{employee.name} · {selected?.label}</p>
    {result === 'unknown' ? <Banner tone="warning">Ответ на выпуск потерян. Проверьте состояние, чтобы получить выданное приглашение.</Banner>
      : result === 'joined' ? <Banner tone="success">Прежний доступ закрыт. Область отчётов передана допуску • 5C81.</Banner>
      : <>
        <Banner tone="success">Ссылка действует 24 часа. После подключения нового телефона использовать её повторно нельзя.</Banner>
        <TextField label="Ссылка приглашения" value={link} readOnly />
      </>}
    <div className="flex flex-wrap gap-2">
      {result === 'invited' && <Button variant="outlined" onClick={async () => {
        try { await navigator.clipboard.writeText(link); setCopied(true); } catch { setCopied(false); }
      }}>{copied ? 'Ссылка скопирована' : 'Скопировать ссылку'}</Button>}
      {result === 'unknown' && <Button onClick={() => setResult('invited')}>Проверить состояние</Button>}
      {result === 'invited' && <Button variant="text" onClick={() => setResult('joined')}>Смоделировать подключение</Button>}
    </div>
  </section>;

  return <div className="space-y-4">
    <section className="space-y-5 rounded-lg border border-outline-variant bg-surface p-4 sm:p-6">
      <header className="space-y-1">
        <p className="text-label-large text-on-surface-variant">{variants[variant].trail}</p>
        <h2 className="text-headline-small">{variants[variant].title}</h2>
      </header>
      {directoryUnavailable ? <Banner tone="info">В этой роли раздел «Сотрудники» недоступен.</Banner>
        : variant === 'a' ? <div className="space-y-3">
          {result ? <ListItem headline={employee.name} supporting={employee.job} passive /> : employees.map(item =>
            <ListItem key={item.id} headline={item.name} supporting={item.job}
              selected={item.id === employeeId} onClick={() => selectEmployee(item.id)} />)}
          {!denied && !result && <div className="space-y-4 rounded-md bg-surface-container-low p-4">
            <h3 className="text-title-medium">Замена допуска</h3>
            {picker}
            <Button disabled={!selected || blocked} onClick={start}>Продолжить замену</Button>
          </div>}
        </div> : variant === 'b' ? <div className="grid gap-4 lg:grid-cols-[minmax(0,2fr)_minmax(0,3fr)]">
          <div className="rounded-md bg-surface-container-low p-4">{employeePicker}</div>
          <div className="space-y-4 rounded-md border border-outline-variant p-4">
            <div><h3 className="text-title-large">{employee.name}</h3><p className="text-body-medium text-on-surface-variant">{employee.job}</p></div>
            {!denied && !result && <>{picker}<Button disabled={!selected || blocked} onClick={start}>Заменить выбранный допуск</Button></>}
          </div>
        </div> : <div className="flex flex-wrap items-center justify-between gap-4 rounded-md bg-surface-container-low p-4">
          <div><h3 className="text-title-medium">Отчёты по стройкам</h3><p className="text-body-medium text-on-surface-variant">РП «Восточная» · Склад «Северный»</p></div>
          {!denied && !result && !blocked && <Button onClick={start}>Заменить допуск</Button>}
        </div>}
      {blocked && !denied && !directoryUnavailable && <Banner tone="warning">Этот допуск отозван по увольнению. Передача области недоступна.</Banner>}
    </section>
    {resultPanel}
    <Modal open={open} onOpenChange={setOpen} title={step === 0 ? 'Выбрать сотрудника'
      : step === 1 ? 'Выбрать прежний допуск' : 'Подтвердить замену'} footer={<>
      <ModalExit />
      {variant === 'c' && step > 0 && !stale && <ModalAction onClick={() => setStep(step - 1)}>Назад</ModalAction>}
      <ModalPrimary disabled={step > 0 && !selected && !stale} onClick={advance}>
        {stale ? 'Обновить список' : step < 2 ? 'Продолжить' : 'Выдать приглашение'}
      </ModalPrimary>
    </>}>
      <div className="space-y-4">
        {step === 0 ? employeePicker : step === 1 ? <>
          <p className="text-body-medium">{employee.name}</p>
          {refreshed && <Banner tone="info">Список обновлён. Сверьте выбранный допуск.</Banner>}
          {picker}
        </> : <>
          <div>
            <h3 className="text-title-medium">{employee.name} · {selected?.label}</h3>
            <p className="text-body-medium text-on-surface-variant">{selected?.description}</p>
          </div>
          {stale ? <Banner tone="error">Допуск изменился. Обновите список и проверьте выбранную запись.</Banner>
            : <Banner tone="warning">При подключении нового телефона область отчётов выбранного допуска перейдёт ему. Прежний доступ будет закрыт, а уже закрытый доступ останется закрытым.</Banner>}
          {scenario === 'http' && <Banner tone="warning">HTTP не шифрует связь. Используйте ссылку только в доверенной сети.</Banner>}
          <p className="text-body-medium">Срок ссылки — 24 часа.</p>
        </>}
      </div>
    </Modal>
  </div>;
}

export function ReplacementPreview({ page }: { page: string | null }) {
  const [variant, setVariant] = useState<Variant>(page === 'b' || page === 'c' ? page : 'a');
  const [role, setRole] = useState<Role>('manager');
  const [scenario, setScenario] = useState<Scenario>('normal');
  const pages: Variant[] = ['a', 'b', 'c'];
  return <main className="mx-auto max-w-5xl space-y-4 p-4 sm:p-6">
    <header className="space-y-1">
      <h1 className="text-headline-medium">Замена допуска устройства</h1>
      <p className="text-body-medium text-on-surface-variant">Интерактивный макет · демонстрационные данные</p>
    </header>
    <nav aria-label="Варианты макета" className="flex flex-wrap gap-2">
      {pages.map(id => <Button key={id} variant={id === variant ? 'tonal' : 'text'}
        aria-current={id === variant ? 'page' : undefined} onClick={() => setVariant(id)}>{variants[id].label}</Button>)}
    </nav>
    <div className="grid gap-3 sm:grid-cols-2">
      <Choice label="Роль" value={role} options={roles} onChange={setRole} />
      <Choice label="Сценарий" value={scenario} options={scenarios} onChange={setScenario} />
    </div>
    <Mockup key={`${variant}-${role}-${scenario}`} variant={variant} role={role} scenario={scenario} />
  </main>;
}
