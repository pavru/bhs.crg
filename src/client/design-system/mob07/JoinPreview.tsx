import { useState } from 'react';
import { Button } from '@/shared/ui/Button';
import { SegmentedButton } from '@/shared/ui/SegmentedButton';
import { Select, SelectItem } from '@/shared/ui/Select';
import { TextField } from '@/shared/ui/TextField';
import { ThemeToggle } from '@/shared/ui/ThemeToggle';

const variants = [
  { value: 'a', label: 'А · По шагам' },
  { value: 'b', label: 'Б · Ручной ввод сразу' },
  { value: 'c', label: 'В · Сначала профиль' },
];

const scenarios = [
  { id: 'link', label: 'Публичная ссылка · APK ещё не установлен', address: 'https://montazh.example', transport: 'https-system' },
  { id: 'installed', label: 'Публичная ссылка · Приложение установлено', address: 'https://montazh.example', transport: 'https-system' },
  { id: 'camera', label: 'Мессенджер · Камера недоступна', address: 'https://brigada.internal', transport: 'https-pinned' },
  { id: 'http', label: 'Приглашение · Незащищённый HTTP', address: 'http://montazh.example', transport: 'http' },
  { id: 'change', label: 'Другая компания · На телефоне есть очередь', address: 'https://brigada.internal', transport: 'https-pinned' },
];

type Scenario = typeof scenarios[number];
type Step = 'install' | 'profile' | 'source' | 'manual' | 'scan' | 'confirm' | 'connected';

export function JoinPreview({ page }: { page: string | null }) {
  const [variant, setVariant] = useState(variants.find(item => item.value === page)?.value ?? 'a');
  const [scenario, setScenario] = useState(scenarios[0]);
  const [revision, reset] = useState(0);
  return <main className="mx-auto grid max-w-4xl gap-6 p-4 sm:p-8">
    <header className="flex items-center justify-between gap-3">
      <h1 className="text-headline-small">Подключение Android</h1>
      <ThemeToggle label="Цветовая тема" />
    </header>
    <SegmentedButton items={variants} value={variant} onChange={setVariant} aria-label="Вариант" />
    <div className="flex flex-wrap items-end gap-3">
      <Select label="Сценарий" value={scenario.id} onValueChange={id => {
        const selected = scenarios.find(item => item.id === id);
        if (selected) setScenario(selected);
      }}>
        {scenarios.map(item => <SelectItem key={item.id} value={item.id}>{item.label}</SelectItem>)}
      </Select>
      <Button variant="text" onClick={() => reset(previous => previous + 1)}>Начать заново</Button>
    </div>
    <ConnectionFlow key={variant + scenario.id + revision} variant={variant} scenario={scenario} />
  </main>;
}

function ConnectionFlow({ variant, scenario }: { variant: string; scenario: Scenario }) {
  const start: Step = variant === 'b' ? 'manual' : variant === 'c' ? 'profile' : 'source';
  const hasPublicLink = scenario.id === 'link' || scenario.id === 'installed';
  const [step, go] = useState<Step>(hasPublicLink ? 'install' : scenario.id === 'change' ? 'connected' : start);
  const [installed, setInstalled] = useState(scenario.id !== 'link');
  const [address, setAddress] = useState(scenario.address);
  const [transport, setTransport] = useState(scenario.transport);
  const [code, setCode] = useState('');
  const [fingerprint, setFingerprint] = useState('');
  const [error, setError] = useState('');
  const [oldProfile, setOldProfile] = useState(scenario.id === 'change');
  const [disconnect, askDisconnect] = useState(false);
  const organization = address.includes('brigada') ? 'Тихоокеанские сети' : 'Монтаж‑Восток';

  function move(next: Step) {
    setError('');
    go(next);
  }

  function readManual() {
    if (!address.trim() || !code.trim()) return setError('Введите адрес и код приглашения.');
    if (transport === 'https-pinned' && fingerprint !== 'sha256/пример') {
      return setError('Ключ сервера не совпал. Сверьте отпечаток из приглашения.');
    }
    move('confirm');
  }

  const confirmation = <div className="grid gap-4 rounded-large bg-surface-container p-4" aria-label="Подтверждение компании">
    <h3 className="text-title-large">Подключиться к компании?</h3>
    <div className="flex items-center gap-3">
      <span aria-hidden="true" className="grid size-12 place-items-center rounded-medium bg-primary-container text-on-primary-container">{organization[0]}</span>
      <div className="min-w-0">
        <strong>{organization}</strong>
        <p className="break-all text-body-medium text-on-surface-variant">{address}</p>
      </div>
    </div>
    {transport === 'http' && <p role="status" className="rounded-medium bg-error-container p-3 text-on-error-container">HTTP · Данные передаются без шифрования</p>}
    <div className="flex flex-wrap gap-2">
      <Button onClick={() => move('connected')}>Подключиться</Button>
      <Button variant="text" onClick={() => move(start)}>Отказаться</Button>
    </div>
  </div>;

  return <section className="mx-auto grid w-full max-w-lg gap-4 rounded-extra-large border border-outline-variant bg-surface p-5 text-on-surface">
    {step === 'install' && <>
      <h2 className="text-headline-small">Приглашение в BHS.CRG</h2>
      <p>{address}</p>
      <p className="text-body-medium text-on-surface-variant">{installed
        ? scenario.id === 'installed' ? 'Откройте это приглашение в приложении.' : 'Снова откройте исходную ссылку из сообщения, затем откройте приглашение в приложении.'
        : 'Скачайте APK и завершите установку. Затем вернитесь к этой ссылке.'}</p>
      {installed
        ? <Button onClick={() => move('confirm')}>Открыть приглашение</Button>
        : <Button onClick={() => setInstalled(true)}>Скачать и установить APK</Button>}
    </>}
    {(step === 'profile' || step === 'connected') && <>
      <h2 className="text-headline-small">Профиль</h2>
      {step === 'connected' ? <>
        <div className="grid gap-1 rounded-large bg-surface-container p-4">
          <strong>{oldProfile ? 'Монтаж‑Восток' : organization}</strong>
          <p className="break-all text-body-medium text-on-surface-variant">{oldProfile ? 'https://montazh.example' : address}</p>
          {!oldProfile && transport === 'http' && <p className="rounded-medium bg-error-container p-3 text-on-error-container">HTTP · Данные передаются без шифрования</p>}
        </div>
        {oldProfile && <p>На телефоне ждут отправки 2 отчёта этой компании.</p>}
        {scenario.id === 'change' && !oldProfile && <p>На телефоне сохранены 2 отчёта прежней компании «Монтаж‑Восток».</p>}
        {disconnect ? <div className="grid gap-3 rounded-large bg-surface-container p-4">
          <p>Отчёты и очередь останутся на телефоне в прежней компании.</p>
          <div className="flex flex-wrap gap-2">
            <Button onClick={() => { setOldProfile(false); askDisconnect(false); move(start); }}>Отключиться</Button>
            <Button variant="text" onClick={() => askDisconnect(false)}>Остаться</Button>
          </div>
        </div> : <Button variant="outlined" onClick={() => askDisconnect(true)}>Отключиться</Button>}
      </> : <>
        <p>Подключите рабочую компанию, чтобы открыть свои отчёты.</p>
        <Button onClick={() => move('source')}>Добавить подключение</Button>
      </>}
    </>}
    {step === 'source' && <>
      <h2 className="text-headline-small">{variant === 'c' ? 'Добавить подключение' : 'Подключение к компании'}</h2>
      <p className="text-body-medium text-on-surface-variant">Возьмите QR или данные из сообщения менеджера.</p>
      <Button onClick={() => move('scan')}>Сканировать QR</Button>
      <Button variant="outlined" onClick={() => move('manual')}>Ввести вручную</Button>
    </>}
    {step === 'scan' && <>
      <h2 className="text-headline-small">Сканировать приглашение</h2>
      {scenario.id === 'camera' ? <p role="status">Камера недоступна. Используйте данные из сообщения.</p>
        : <Button onClick={() => move('confirm')}>Применить QR из примера</Button>}
      <Button variant="outlined" onClick={() => move('manual')}>Ввести вручную</Button>
    </>}
    {(step === 'manual' || (step === 'confirm' && variant === 'b')) && <>
      <h2 className="text-headline-small">Данные приглашения</h2>
      <TextField label="Адрес сервера" value={address} onChange={event => { setAddress(event.target.value); move('manual'); }} />
      <TextField label="Одноразовый код" value={code} onChange={event => { setCode(event.target.value); move('manual'); }} />
      <Select label="Режим связи" value={transport} onValueChange={value => { setTransport(value); move('manual'); }}>
        <SelectItem value="https-system">HTTPS · Доверие Android</SelectItem>
        <SelectItem value="https-pinned">HTTPS · Внутренний сертификат</SelectItem>
        <SelectItem value="http">HTTP · Без шифрования</SelectItem>
      </Select>
      {transport === 'https-pinned' && <TextField label="Отпечаток ключа" value={fingerprint} onChange={event => { setFingerprint(event.target.value); move('manual'); }} />}
      {error && <p role="alert" className="text-error">{error}</p>}
      <div className="flex flex-wrap gap-2">
        <Button onClick={readManual}>Проверить сервер</Button>
        <Button variant="text" onClick={() => move('scan')}>Сканировать QR</Button>
        <Button variant="text" onClick={() => { setCode('MOB07'); setFingerprint('sha256/пример'); move('manual'); }}>Вставить пример</Button>
      </div>
    </>}
    {step === 'confirm' && <>{variant !== 'b' && <h2 className="text-headline-small">{variant === 'c' ? 'Подключение в профиле' : 'Проверка компании'}</h2>}{confirmation}</>}
  </section>;
}
