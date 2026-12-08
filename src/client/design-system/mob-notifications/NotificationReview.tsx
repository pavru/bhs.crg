import { useState } from 'react';
import { Banner } from '@/shared/ui/Banner';
import { Button, IconButton } from '@/shared/ui/Button';
import { Card } from '@/shared/ui/Card';
import { Modal, ModalAction, ModalPrimary } from '@/shared/ui/Modal';
import { Icon } from '@/shared/ui/Icon';
import { ListItem } from '@/shared/ui/ListItem';
import { ArrowBack, ArrowForward, Assignment, CheckCircle, Checklist, CloudDone, LockIcon, Notifications, NotificationsOff, Person } from '@/shared/ui/icons';
import { SegmentedButton } from '@/shared/ui/SegmentedButton';
import { Switch } from '@/shared/ui/Switch';
import { TextField } from '@/shared/ui/TextField';
import { ThemeToggle } from '@/shared/ui/ThemeToggle';

const variants = [
  { value: 'a', label: 'А · Профиль', description: 'Постоянная строка в «Профиле». Монтажник включает уведомления, когда ему удобно.' },
  { value: 'b', label: 'Б · Привязка', description: 'Карточка после подключения устройства. Можно сразу разрешить уведомления или перейти к работе.' },
  { value: 'c', label: 'В · Событие', description: 'После первого возврата или нового задания подсказка появится рядом с этим событием. Получите возврат или получите задания и откройте «Задания».' },
] as const;
type Variant = typeof variants[number]['value'];
type Event = 'return' | 'assignment';
type Permission = 'ask' | 'allowed' | 'denied';
type Screen = 'welcome' | 'reports' | 'assignments' | 'connection' | 'profile' | 'settings' | 'returned' | 'editor';
const eventLabel: Record<Event, string> = { return: 'Отчёт на доработке', assignment: 'Появились новые задания' };
const channelLabel: Record<Event, string> = { return: 'Возвраты отчётов', assignment: 'Дневные задания' };
const navigation = [
  { screen: 'reports', name: 'Отчёты', icon: Assignment },
  { screen: 'assignments', name: 'Задания', icon: Checklist },
  { screen: 'connection', name: 'Связь', icon: CloudDone },
  { screen: 'profile', name: 'Профиль', icon: Person },
] as const;
type Channel = { enabled: boolean; sound: boolean };
const initialChannels: Record<Event, Channel> = {
  return: { enabled: true, sound: true }, assignment: { enabled: true, sound: true },
};
const catalog = './?section=mockups&project=mob-field-notifications';

export function NotificationReview({ page }: { page: string | null }) {
  const [variant, setVariant] = useState<Variant>(variants.find(item => item.value === page)?.value ?? 'a');
  const [reset, setReset] = useState(0);
  function choose(value: Variant) {
    setVariant(value);
    const url = new URL(location.href);
    url.searchParams.set('page', value);
    history.replaceState(history.state, '', url);
  }

  return <main className="notification-review">
    <header className="notification-review-top">
      <a href={catalog} className="text-label-large text-primary">BHS.CRG UI</a>
      <ThemeToggle label="Цветовая тема" />
    </header>
    <div className="notification-review-layout">
      <div className="notification-review-intro">
        <h1 className="text-headline-large">Уведомления полевого клиента</h1>
        <p className="text-body-medium text-on-surface-variant">Где предложить разрешить уведомления о возвратах отчётов и новых дневных заданиях?</p>
        <SegmentedButton items={variants.map(({ value, label }) => ({ value, label }))} value={variant} onChange={choose} aria-label="Вариант макета" />
        <p className="text-body-medium">{variants.find(item => item.value === variant)?.description}</p>
      </div>
      <Phone key={variant + reset} variant={variant} onReset={() => setReset(value => value + 1)} />
    </div>
  </main>;
}

function Phone({ variant, onReset }: { variant: Variant; onReset: () => void }) {
  const [screen, setScreen] = useState<Screen>(variant === 'a' ? 'profile' : variant === 'b' ? 'welcome' : 'reports');
  const [settingsFrom, setSettingsFrom] = useState<Screen>('profile');
  const [permission, setPermission] = useState<Permission>('ask');
  const [permissionOpen, setPermissionOpen] = useState(false);
  const [channels, setChannels] = useState(initialChannels);
  const [active, setActive] = useState<Event[]>([]);
  const [signals, setSignals] = useState<Event[]>([]);
  const [hint, setHint] = useState<Event>();
  const [offered, setOffered] = useState(false);
  const [shade, setShade] = useState(false);
  const [minimized, setMinimized] = useState(false);
  const [pending, setPending] = useState<Event>();
  const [draft, setDraft] = useState('24');
  const [message, setMessage] = useState('');

  function open(next: Screen) {
    setScreen(next);
    setMessage('');
  }
  function arrive(event: Event) {
    if (active.includes(event)) return;
    setActive(previous => [...previous, event]);
    if (variant === 'c' && !offered && permission === 'ask') {
      setHint(event);
      setOffered(true);
    }
    if (minimized && permission === 'allowed' && channels[event].enabled)
      setSignals(previous => [...new Set([...previous, event])]);
    setMessage('');
  }
  function expire() {
    setActive([]);
    setHint(undefined);
  }
  function dismissOffer() {
    setHint(undefined);
    if (screen === 'welcome') open('reports');
  }
  function choosePermission(value: Permission) {
    setPermissionOpen(false);
    setPermission(value);
    dismissOffer();
  }
  function settings() {
    setSettingsFrom(screen);
    open('settings');
  }
  function target(event: Event) {
    open(event === 'return' ? active.includes(event) ? 'returned' : 'reports' : 'assignments');
    if (!active.includes(event)) setMessage(event === 'return'
      ? 'Этот отчёт уже не требует исправления.' : 'Эти задания уже недоступны.');
  }
  function tap(event: Event) {
    setSignals(previous => previous.filter(item => item !== event));
    setShade(false);
    setMinimized(false);
    if (screen === 'editor') setPending(event);
    else target(event);
  }
  function finishEditing() {
    if (pending) {
      target(pending);
      setPending(undefined);
    } else open('reports');
  }
  function updateChannel(event: Event, patch: Partial<Channel>) {
    setChannels(previous => ({ ...previous, [event]: { ...previous[event], ...patch } }));
    if (patch.enabled === false) setSignals(previous => previous.filter(item => item !== event));
  }

  const enable = <Button variant="filled" onClick={() => setPermissionOpen(true)}>Включить уведомления</Button>;
  const matchedHint = (screen === 'reports' && hint === 'return') || (screen === 'assignments' && hint === 'assignment');
  const appNav = !minimized && !shade && screen !== 'welcome' && screen !== 'settings' && screen !== 'editor';
  const showAndroid = shade || minimized;
  const back = screen === 'settings' ? () => open(settingsFrom) : screen === 'returned' ? () => open('reports') : undefined;

  return <>
    <aside className="notification-review-controls" aria-label="Управление макетом">
      <h2 className="text-title-medium">Проверить сценарий</h2>
      <div className="notification-control-buttons">
        <Button variant="outlined" onClick={() => arrive('return')}>Получить возврат</Button>
        <Button variant="outlined" onClick={() => arrive('assignment')}>Получить задания</Button>
        <Button variant="text" disabled={active.length === 0} onClick={expire}>Цель устарела</Button>
      </div>
      <div className="notification-control-buttons">
        <Button variant="tonal" onClick={() => { setMinimized(!minimized); setShade(false); }}>
          {minimized ? 'Открыть приложение' : 'Свернуть приложение'}
        </Button>
        <Button variant="text" onClick={onReset}>Начать сначала</Button>
      </div>
      <p className="text-body-small text-on-surface-variant">Кнопки имитируют обмен с сервером и Android. После сворачивания получите событие и нажмите на уведомление.</p>
    </aside>
    <section className="notification-phone" aria-label="Интерактивный экран телефона">
      <header className="notification-appbar">
        {back && !showAndroid && <IconButton icon={ArrowBack} label="Назад" onClick={back} />}
        <strong className="text-title-medium">{showAndroid ? 'Android' : 'BHS.CRG'}</strong>
        <IconButton icon={Notifications} label={shade ? 'Закрыть панель уведомлений' : 'Панель уведомлений Android'} onClick={() => {
          if (minimized) setMinimized(false);
          else setShade(!shade);
        }} />
      </header>
      <div className="notification-phone-content" key={showAndroid ? 'android' : screen}>
        {showAndroid ? <div className="notification-system-screen">
          <div className="notification-lock">
            <Icon icon={LockIcon} size={24} />
            <strong className="text-display-small">18:40</strong>
            <span className="text-body-medium">Понедельник, 7 декабря</span>
          </div>
          {signals.length ? signals.map(event => <Card key={event} variant="elevated" icon={Notifications} title={eventLabel[event]} onClick={() => tap(event)}>
            <p>BHS.CRG{channels[event].sound ? '' : ' · Без звука'}</p>
          </Card>) : <p className="notification-empty text-body-medium">Нет уведомлений</p>}
          <Button variant="text" onClick={() => { setShade(false); setMinimized(false); }}>Вернуться в приложение</Button>
        </div> : <>
          {screen === 'welcome' && <>
            <Heading title="Устройство подключено" detail="Монтаж-Восток · Сергей Мельников" />
            <Card title="Уведомления о работе" icon={Notifications} variant="filled">
              <p>Узнавайте о возвратах отчётов и новых заданиях, даже когда приложение свёрнуто.</p>
              <div className="notification-inline-actions">{enable}<Button variant="text" onClick={dismissOffer}>Позже</Button></div>
            </Card>
          </>}
          {screen === 'profile' && <>
            <Heading title="Профиль" detail="Монтаж-Восток" />
            <Card title="Сергей Мельников" icon={Person} variant="outlined"><p>Монтажник · Устройство подключено</p></Card>
            <div className="notification-profile-settings">
              <h3 className="text-title-medium">Рабочие уведомления</h3>
              <ListItem headline={permission === 'ask' ? 'Включить уведомления' : 'Настройки Android'}
                supporting={permission === 'allowed' ? 'Разрешены на телефоне' : permission === 'denied' ? 'Запрещены в Android' : 'Возвраты отчётов и новые задания'}
                icon={permission === 'denied' ? NotificationsOff : Notifications}
                trailing={<Icon icon={ArrowForward} size={20} />}
                onClick={permission === 'ask' ? () => setPermissionOpen(true) : settings} />
            </div>
            <p className="text-body-medium text-on-surface-variant">Напоминание о сдаче смены · 19:00</p>
          </>}
          {screen === 'settings' && <>
            <Heading title="Уведомления приложения" detail="Настройки Android · BHS.CRG" />
            <div className="notification-setting">
              <span>Разрешить уведомления</span>
              <Switch label="Разрешить уведомления" checked={permission === 'allowed'} onChange={value => {
                setPermission(value ? 'allowed' : 'denied');
                if (!value) setSignals([]);
              }} />
            </div>
            {permission === 'allowed' && (Object.keys(channelLabel) as Event[]).map(event => <Card key={event} title={channelLabel[event]} variant="outlined">
              <div className="notification-setting"><span>Показывать</span>
                <Switch label={`Показывать · ${channelLabel[event]}`} checked={channels[event].enabled} onChange={enabled => updateChannel(event, { enabled })} /></div>
              <div className="notification-setting"><span>Звук</span>
                <Switch label={`Звук · ${channelLabel[event]}`} checked={channels[event].sound} disabled={!channels[event].enabled} onChange={sound => updateChannel(event, { sound })} /></div>
            </Card>)}
            <p className="text-body-medium text-on-surface-variant">Напоминание об отчёте — отдельная категория.</p>
          </>}
          {screen === 'reports' && <Heading title="Мои отчёты" detail="Сменные отчёты и черновики" />}
          {screen === 'assignments' && <Heading title="Мои задания" detail="Сегодня · 7 декабря" />}
          {message && <Banner tone="info">{message}</Banner>}
          {matchedHint && <Card title={hint === "return" ? "Узнавайте о возвратах отчётов" : "Узнавайте о новых заданиях"} variant="filled" icon={Notifications}>
            <p>Получайте уведомления о возвратах отчётов и новых заданиях, даже когда приложение свёрнуто.</p>
            <div className="notification-inline-actions">{enable}<Button variant="text" onClick={dismissOffer}>Позже</Button></div>
          </Card>}
          {screen === 'reports' && <>
            <h3 className="text-title-medium">На доработке</h3>
            {active.includes('return')
              ? <Card title="7 декабря · Дневная смена" variant="outlined" onClick={() => open('returned')}><p>Стройка «Северная» · Возвращён</p></Card>
              : <p className="text-body-medium text-on-surface-variant">Отчётов на доработке нет</p>}
            <h3 className="text-title-medium">Черновики</h3>
            <Card title="7 декабря · Ночная смена" variant="outlined" onClick={() => open('editor')}><p>Стройка «Северная» · Прокладка кабеля</p></Card>
          </>}
          {screen === 'assignments' && (active.includes('assignment') ? <>
            <h3 className="text-title-medium">Стройка «Северная»</h3>
            <Card title="Прокладка кабеля" icon={Checklist} variant="outlined"><p>Секция Б · План 36 м</p></Card>
            <Card title="Монтаж лотка" icon={Checklist} variant="outlined"><p>Секция Б · План 12 м</p></Card>
          </> : <p className="text-body-medium text-on-surface-variant">Новых заданий на сегодня нет</p>)}
          {screen === 'returned' && <>
            <Heading title="7 декабря · Дневная смена" detail="Стройка «Северная»" />
            <Banner tone="warning">На доработке · Уточните фактический объём по секции Б.</Banner>
            <Card title="Прокладка кабеля" variant="outlined"><p>Секция Б · 36 м</p></Card>
          </>}
          {screen === 'editor' && <>
            <Heading title="Прокладка кабеля" detail="Черновик · 7 декабря, ночная смена" />
            {pending && <Banner tone="info">Уведомление откроется после завершения ввода.</Banner>}
            <TextField label="Фактический объём, м" value={draft} onChange={event => setDraft(event.currentTarget.value)} />
            <Button variant="filled" onClick={finishEditing} icon={<Icon icon={ArrowForward} />}>Сохранить строку</Button>
          </>}
          {screen === 'connection' && <>
            <Heading title="Связь" detail="Монтаж-Восток · В сети" />
            <Card title="Обмен завершён" icon={CheckCircle} variant="outlined"><p>Последняя проверка в 18:40</p></Card>
          </>}
        </>}
      </div>
      {appNav && <nav className="notification-nav" aria-label="Разделы приложения">
        {navigation.map(item => {
          const selected = screen === item.screen || (screen === 'returned' && item.screen === 'reports');
          return <Button key={item.screen} variant={selected ? 'tonal' : 'text'} aria-current={selected ? 'page' : undefined}
            icon={<Icon icon={item.icon} size={24} />} onClick={() => open(item.screen)}>{item.name}</Button>;
        })}
      </nav>}
    </section>
    <Modal open={permissionOpen} onOpenChange={setPermissionOpen} question nothingToLose
      title="Разрешить BHS.CRG отправлять уведомления?"
      footer={<><ModalAction onClick={() => choosePermission('denied')}>Не разрешать</ModalAction>
        <ModalPrimary onClick={() => choosePermission('allowed')}>Разрешить</ModalPrimary></>}>
      <p>Системный запрос Android в макете.</p>
    </Modal>
  </>;
}

function Heading({ title, detail }: { title: string; detail: string }) {
  return <div className="notification-heading">
    <h2 className="text-headline-small">{title}</h2>
    <p className="text-body-medium text-on-surface-variant">{detail}</p>
  </div>;
}
