import { useState } from 'react';
import { Banner } from '@/shared/ui/Banner';
import { Button } from '@/shared/ui/Button';
import { SegmentedButton } from '@/shared/ui/SegmentedButton';
import { Select, SelectItem } from '@/shared/ui/Select';
import { Switch } from '@/shared/ui/Switch';
import { TextField } from '@/shared/ui/TextField';
import { ThemeToggle } from '@/shared/ui/ThemeToggle';

const variants = {
  a: 'А · Карточка в отчётах',
  b: 'Б · Общая плашка',
  c: 'В · Индикатор связи',
} as const;
type Variant = keyof typeof variants;
const options: Variant[] = ['a', 'b', 'c'];
const catalogUrl = './?section=mockups&project=mob-field-version-compatibility';
const cases = {
  recommended: { label: 'Рекомендуемое обновление', title: 'Доступно обновление',
    detail: 'Можно установить версию 3.4.0. Отчёты и фото продолжают отправляться.', tone: 'info', apk: true, pause: false },
  mandatory: { label: 'Отправка приостановлена', title: 'Для отправки нужно обновление',
    detail: 'Черновики и фото остаются на устройстве. После обновления отправка продолжится.', tone: 'warning', apk: true, pause: true },
  unavailable: { label: 'Подходящего APK нет', title: 'Обновление пока недоступно',
    detail: 'Отправка на паузе. Попросите администратора опубликовать APK для этого сервера.', tone: 'warning', apk: false, pause: true },
  ahead: { label: 'Клиент новее, общий протокол есть', title: 'Связь с сервером работает',
    detail: 'Установленная версия новее выпуска на сервере. Отчёты и фото продолжают отправляться.', tone: 'success', apk: false, pause: false },
  protocol: { label: 'Клиент новее, общего протокола нет', title: 'Сервер не поддерживает эту версию',
    detail: 'Обмен приостановлен. Можно работать с локальными отчётами. Обратитесь к администратору сервера.', tone: 'warning', apk: false, pause: true },
  offline: { label: 'Нет сети', title: 'Нет связи с сервером',
    detail: 'Проверим совместимость при восстановлении связи. Черновики и очередь остаются на устройстве.', tone: 'info', apk: false, pause: false },
  ready: { label: 'Обмен восстановлен', title: 'Совместимость подтверждена',
    detail: 'Приложение готово отправить сохранённые отчёты и фото.', tone: 'success', apk: false, pause: false },
} as const;
type Scenario = keyof typeof cases;
const scenarios = Object.keys(cases) as Scenario[];
type Screen = 'join' | 'reports' | 'editor' | 'connection' | 'installer';

export function Review({ page }: { page: string | null }) {
  const [variant, setVariant] = useState(options.find(item => item === page) ?? 'a');
  const [scenario, setScenario] = useState<Scenario>('mandatory');
  const [screen, setScreen] = useState<Screen>('join');
  const [installReturn, setInstallReturn] = useState<Screen>('join');
  const [tablet, setTablet] = useState(false);
  const [large, setLarge] = useState(false);
  const [queued, setQueued] = useState(0);
  const [volume, setVolume] = useState('42');
  const [message, setMessage] = useState('');
  const state = cases[scenario];
  const showSummary = state.apk || state.pause || scenario === 'offline';
  const statusLabel = state.pause ? 'Доставка на паузе' : state.apk ? 'Есть обновление' : '';

  function go(next: Screen) {
    setMessage('');
    setScreen(next);
  }

  function choose(next: Variant) {
    setVariant(next);
    const url = new URL(location.href);
    url.searchParams.set('page', next);
    history.replaceState(history.state, '', url);
  }

  function sync() {
    if (state.pause || scenario === 'offline') {
      setMessage(state.detail);
      return;
    }
    setQueued(0);
    setMessage('Синхронизация завершена.');
  }

  function update() {
    setInstallReturn(screen === 'join' ? 'join' : 'connection');
    go('installer');
  }
  const details = () => go('connection');
  const banner = <Banner tone={state.tone} actions={state.apk
    ? [{ label: 'Скачать обновление', onClick: update }]
    : [{ label: 'Подробнее', onClick: details }]}>{state.title}. {state.detail}</Banner>;

  return <main className="field-version-preview">
    <header className="field-version-row">
      <a href={catalogUrl} className="text-label-large text-primary">BHS.CRG UI</a>
      <ThemeToggle label="Цветовая тема" />
    </header>
    <h1 className="text-headline-small">Обновление полевого приложения</h1>
    <div className="field-version-controls">
      <SegmentedButton items={options.map(value => ({ value, label: variants[value].split(' · ')[0] }))}
        value={variant} onChange={choose} aria-label="Вариант макета" />
      <p className="text-body-medium">{variants[variant]}</p>
      <Select label="Сценарий в макете" value={scenario} onValueChange={value => {
        const next = scenarios.find(item => item === value);
        if (next) { setScenario(next); setMessage(''); }
      }}>
        {scenarios.map(item => <SelectItem key={item} value={item}>{cases[item].label}</SelectItem>)}
      </Select>
      <div className="field-version-row">
        <span>Планшет</span><Switch label="Планшет" checked={tablet} onChange={setTablet} />
        <span>Крупный шрифт</span><Switch label="Крупный шрифт" checked={large} onChange={setLarge} />
        <Button onClick={() => { setVolume('42'); setQueued(0); go('join'); }}>К приглашению</Button>
      </div>
    </div>
    <section className="field-version-device" data-size={tablet ? 'tablet' : 'phone'}
      data-font={large ? 'large' : 'normal'} aria-label="Макет Android">
      <div className="field-version-row field-version-appbar">
        <strong>BHS.CRG</strong>
      </div>
      <div className="field-version-scroll">
        {screen !== 'join' && screen !== 'editor' && screen !== 'installer' && screen !== 'connection' &&
          variant === 'b' && showSummary && banner}
        <div className="field-version-body">
          {screen === 'join' && <>
            <h2>Подключение к компании</h2>
            <p>Электромонтаж · field.example.test</p>
            <Banner tone={state.tone}>{state.title}. {state.detail}</Banner>
            <div className="field-version-row">
              {state.apk && <Button variant="tonal" onClick={update}>Скачать обновление</Button>}
              <Button variant="filled" disabled={scenario === 'protocol' || scenario === 'offline'}
                onClick={() => go('reports')}>Подключиться</Button>
            </div>
          </>}
          {screen === 'reports' && <>
            <h2>Мои отчёты</h2>
            {variant === 'a' && showSummary && <section className="field-version-card">
              <h3>{state.title}</h3>
              <p>{state.detail}</p>
              <div className="field-version-row">
                {state.apk && <Button variant="tonal" onClick={update}>Скачать обновление</Button>}
                <Button variant="text" onClick={details}>Открыть связь</Button>
              </div>
            </section>}
            <section className="field-version-card">
              <h3>Корпус 2 · Дневная смена</h3>
              <p>{queued ? 'Ожидает отправки · 1 фото' : 'Черновик · 1 фото'}</p>
              <Button variant="text" onClick={() => go('editor')}>Открыть отчёт</Button>
              {variant === 'c' && showSummary && <Button variant="text" onClick={details}>Статус доставки</Button>}
            </section>
          </>}
          {screen === 'editor' && <>
            <h2>Дневная смена</h2>
            <TextField label="Прокладка кабеля, м" value={volume} onChange={event => setVolume(event.target.value)} />
            <p>1 фото сохранено на устройстве</p>
            <div className="field-version-row">
              <Button variant="tonal" onClick={() => go('reports')}>Сохранить черновик</Button>
              <Button variant="filled" onClick={() => { setQueued(1); go('reports'); }}>Подать смену</Button>
            </div>
            {variant === 'c' && showSummary && <Button variant="text" onClick={details}>Статус доставки</Button>}
          </>}
          {screen === 'connection' && <>
            <h2>Связь</h2>
            <Banner tone={state.tone}>{state.title}. {state.detail}</Banner>
            <div className="field-version-card" aria-label="Очередь">
              <h3>Очередь отправки</h3>
              <p>{queued ? 'Ожидают доставки: 1 отчёт и 1 фото.' : 'Нет ожидающих отчётов и фото.'}</p>
              {state.pause && <p>Доставка возобновится после подтверждения совместимости.</p>}
            </div>
            <div className="field-version-row">
              {state.apk && <Button variant="filled" onClick={update}>Скачать обновление</Button>}
              <Button variant="tonal" onClick={sync}>{state.pause || scenario === 'offline'
                ? 'Проверить снова' : 'Синхронизировать'}</Button>
            </div>
            {message && <p role="status">{message}</p>}
          </>}
          {screen === 'installer' && <>
            <h2>Установщик Android</h2>
            <p>Обновить BHS.CRG до версии 3.4.0? Данные приложения сохранятся.</p>
            <div className="field-version-row">
              <Button variant="text" onClick={() => go(installReturn)}>Отмена</Button>
              <Button variant="filled" onClick={() => { setScenario('ready'); go(installReturn); }}>Обновить</Button>
            </div>
          </>}
        </div>
      </div>
      {screen !== 'join' && screen !== 'installer' && <nav className="field-version-nav" aria-label="Разделы приложения">
        <Button variant={screen === 'reports' ? 'tonal' : 'text'} aria-current={screen === 'reports' ? 'page' : undefined}
          onClick={() => go('reports')}>Отчёты</Button>
        <Button variant={screen === 'connection' ? 'tonal' : 'text'} aria-current={screen === 'connection' ? 'page' : undefined}
          onClick={details}>{variant === 'c' && statusLabel ? `Связь · ${statusLabel}` : 'Связь'}</Button>
      </nav>}
    </section>
  </main>;
}
