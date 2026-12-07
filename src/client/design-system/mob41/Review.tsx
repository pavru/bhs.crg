import { useEffect, useRef, useState } from 'react';
import { Banner } from '@/shared/ui/Banner';
import { Button, IconButton } from '@/shared/ui/Button';
import { Icon } from '@/shared/ui/Icon';
import { ArrowBack, Assignment, Checklist, CloudDone, CloudOff, Person, RestartAlt } from '@/shared/ui/icons';
import { SegmentedButton } from '@/shared/ui/SegmentedButton';
import { Select, SelectItem } from '@/shared/ui/Select';
import { StatusText } from '@/shared/ui/StatusText';
import { Switch } from '@/shared/ui/Switch';
import { ThemeToggle } from '@/shared/ui/ThemeToggle';
import { AssignmentsScreen, ReportList, ReportScreen, ShiftDialog, WorkEditor } from './Screens';
import { initialData, lineKey, manualWork, newReport, reportKey, variants, type DemoData, type Line, type Network, type Report, type Shift, type Variant, type Work } from './sample';

const choices: Variant[] = ['a', 'b', 'c'];
const networkNames = { online: 'В сети', offline: 'Нет связи', rollback: 'Откат API' } as const;
const networks: Network[] = ['online', 'offline', 'rollback'];
const catalogUrl = './?section=mockups&project=mob-41-daily-assignment-entry';

export function Review({ params }: { params: URLSearchParams }) {
  const [variant, setVariant] = useState(choices.find(key => key === params.get('page')) ?? 'a');
  const [network, setNetwork] = useState<Network>('online');
  const [shifted, setShifted] = useState(false);
  const [restart, setRestart] = useState(0);
  const storageKey = `mob41-preview:${variant}`;
  function choose(key: Variant) {
    setVariant(key);
    const url = new URL(location.href);
    url.searchParams.set('page', key);
    history.replaceState(history.state, '', url);
  }
  return <main className="mob41-preview">
    <header className="mob41-review-head">
      <a href={catalogUrl} className="text-label-large text-primary">BHS.CRG UI</a>
      <div className="mob41-theme"><ThemeToggle label="Цветовая тема" /></div>
    </header>
    <div className="mob41-review-layout">
      <aside className="mob41-review-controls">
        <div>
          <h1>Дневные задания на телефоне</h1>
          <p>Три маршрута от задания до сменного отчёта.</p>
        </div>
        <SegmentedButton items={choices.map(value => ({ value, label: variants[value].label.split(' · ')[0] }))}
          value={variant} onChange={choose} aria-label="Вариант макета" />
        <div className="mob41-guide">
          <h2>{variants[variant].label}</h2>
          <p>{variants[variant].instruction}</p>
        </div>
        <div className="mob41-review-settings" aria-label="Условия примера">
          <Select label="Связь в примере" value={network} onValueChange={value => {
            const option = networks.find(item => item === value);
            if (option) setNetwork(option);
          }}>
            {networks.map(item => <SelectItem key={item} value={item}>{networkNames[item]}</SelectItem>)}
          </Select>
          <div className="mob41-switch"><span>Сдвиг графика на сервере</span><Switch label="Сдвиг графика на сервере" checked={shifted} onChange={setShifted} /></div>
          <div className="mob41-actions">
            <Button icon={<Icon icon={RestartAlt} />} onClick={() => setRestart(value => value + 1)}>Перезапустить</Button>
            <Button onClick={() => {
              try { sessionStorage.removeItem(storageKey); } catch { /* Сброс доступен в текущем сеансе. */ }
              setNetwork('online');
              setShifted(false);
              setRestart(value => value + 1);
            }}>Сбросить пример</Button>
          </div>
        </div>
      </aside>
      <Phone key={`${variant}:${restart}`} variant={variant} storageKey={storageKey} network={network} shifted={shifted} />
    </div>
  </main>;
}

type RootScreen = 'reports' | 'assignments' | 'connection' | 'profile';
type Screen = { kind: RootScreen }
  | { kind: 'report'; report: string; blockedTransfer?: boolean }
  | { kind: 'picker'; report: string }
  | { kind: 'editor'; report: string; line: string };
const nav = [
  { kind: 'reports', name: 'Отчёты', icon: Assignment },
  { kind: 'assignments', name: 'Задания', icon: Checklist },
  { kind: 'connection', name: 'Связь', icon: CloudDone },
  { kind: 'profile', name: 'Профиль', icon: Person },
] as const;

function readData(key: string): DemoData {
  try {
    const stored = sessionStorage.getItem(key);
    if (stored) return JSON.parse(stored) as DemoData;
  } catch { /* Макет работает и без доступа к хранилищу браузера. */ }
  return initialData();
}

function Phone({ variant, storageKey, network, shifted }: { variant: Variant; storageKey: string; network: Network; shifted: boolean }) {
  const [data, setData] = useState(() => readData(storageKey));
  const [stack, setStack] = useState<Screen[]>([{ kind: variant === 'a' ? 'assignments' : 'reports' }]);
  const [choice, setChoice] = useState<{ work: Work; date: string }>();
  const [message, setMessage] = useState('');
  const content = useRef<HTMLDivElement>(null);
  const screen = stack[stack.length - 1];
  const report = 'report' in screen ? data.reports.find(item => item.id === screen.report) : undefined;
  const lines = report ? data.lines.filter(item => item.report === report.id) : [];
  const line = screen.kind === 'editor' ? lines.find(item => item.id === screen.line) : undefined;
  const currentNav = screen.kind === 'connection' || screen.kind === 'profile'
    ? screen.kind : variant === 'a' && stack[0].kind === 'assignments' ? 'assignments' : 'reports';

  useEffect(() => {
    try { sessionStorage.setItem(storageKey, JSON.stringify(data)); } catch { /* Локальный сценарий продолжает работать. */ }
  }, [data, storageKey]);
  useEffect(() => { content.current?.scrollTo(0, 0); }, [screen]);

  function open(next: Screen) {
    setMessage('');
    setStack(previous => [...previous, next]);
  }
  function goBack() {
    setMessage('');
    setStack(previous => previous.slice(0, -1));
  }
  function selectRoot(kind: RootScreen) {
    setMessage('');
    setStack([{ kind }]);
  }
  function changeDay(day: string) {
    setMessage('');
    setData(current => ({
      ...current, day, snapshots: network === 'online' ? { ...current.snapshots, [day]: shifted } : current.snapshots,
    }));
  }
  function refresh() {
    if (network !== 'online') {
      setMessage(data.snapshots[data.day] === undefined
        ? 'Не удалось загрузить задания.' : 'Не удалось обновить задания. Сохранённая копия доступна.');
      return;
    }
    setData(current => ({ ...current, snapshots: { ...current.snapshots, [current.day]: shifted } }));
    setMessage('Задания обновлены.');
  }
  function edit(target: Report, work: Work) {
    const id = lineKey(target, work);
    const existing = data.lines.find(item => item.id === id);
    const sameReport = screen.kind === 'report' && screen.report === target.id;
    const fromPicker = screen.kind === 'picker' && screen.report === target.id;
    if (!existing && target.status !== 'draft') {
      open({ kind: 'report', report: target.id, blockedTransfer: true });
      return;
    }
    setData(current => ({
      ...current,
      reports: current.reports.some(item => item.id === target.id) ? current.reports : [target, ...current.reports],
      lines: current.lines.some(item => item.id === id) ? current.lines
        : [...current.lines, { id, report: target.id, work, fact: null, delivery: 'local' }],
    }));
    setMessage('');
    setStack(previous => {
      const base = fromPicker ? previous.slice(0, -1) : previous;
      const editor: Screen = { kind: 'editor', report: target.id, line: id };
      return sameReport || fromPicker ? [...base, editor] : [...base, { kind: 'report', report: target.id }, editor];
    });
  }
  function transfer(work: Work, date: string, shift?: Shift) {
    if (screen.kind === 'picker' && report) {
      edit(report, work);
      return;
    }
    const candidates = data.reports.filter(item => item.site === work.site && item.date === date);
    if (!shift && candidates.length !== 1) {
      setChoice({ work, date });
      return;
    }
    const target = shift
      ? candidates.find(item => item.id === reportKey(work.site, date, shift)) ?? newReport(work.site, date, shift)
      : candidates[0];
    edit(target, work);
  }
  function saveLine(line: Line, fact: string) {
    setData(current => ({ ...current, lines: current.lines.map(item => item.id === line.id ? { ...item, fact, delivery: 'queued' } : item) }));
    goBack();
  }
  function sync(selectedReport?: string) {
    if (network === 'offline') {
      setMessage('Нет связи. Изменения сохранены на телефоне.');
      return;
    }
    const waitingForSupport = new Set(data.lines.filter(item => item.delivery === 'queued' && item.work.id !== 'manual').map(item => item.report));
    setData(current => ({ ...current, lines: current.lines.map(item => {
      const matches = item.delivery === 'queued' && (!selectedReport || selectedReport === item.report);
      return matches && (network !== 'rollback' || !waitingForSupport.has(item.report)) ? { ...item, delivery: 'synced' } : item;
    }) }));
    setMessage(network === 'rollback' && (!selectedReport || waitingForSupport.has(selectedReport))
      ? 'Отчёт со связью ждёт восстановления сервера.' : 'Синхронизация завершена.');
  }

  return <div className="mob41-phone" aria-label="Интерактивный экран телефона">
    <header className="mob41-appbar">
      {stack.length > 1 && <IconButton icon={ArrowBack} label="Назад" onClick={goBack} />}
      <span className="mob41-product">BHS.CRG</span>
      <StatusText icon={network === 'online' ? CloudDone : CloudOff}>{network === 'online' ? 'В сети' : network === 'offline' ? 'Нет связи' : 'Откат API'}</StatusText>
    </header>
    <div ref={content} className="mob41-content">
      {screen.kind === 'reports' && <ReportList reports={data.reports} variant={variant} onOpen={target => open({ kind: 'report', report: target.id })}
        onAssignments={() => open({ kind: 'assignments' })} />}
      {(screen.kind === 'assignments' || screen.kind === 'picker') && <AssignmentsScreen data={data} report={report} network={network}
        onDay={changeDay} onRefresh={refresh} onTransfer={transfer} onBrowse={() => open({ kind: 'assignments' })} message={message} />}
      {screen.kind === 'report' && report && <ReportScreen report={report} lines={lines} variant={variant} network={network} blockedTransfer={!!screen.blockedTransfer}
        message={message} onPick={() => open({ kind: 'picker', report: report.id })} onManual={() => edit(report, manualWork(report.site))}
        onLine={item => edit(report, item.work)} onSync={() => sync(report.id)} onSubmit={() => {
          setData(current => ({ ...current, reports: current.reports.map(item => item.id === report.id ? { ...item, status: 'submitted' } : item) }));
          setMessage('');
        }} />}
      {screen.kind === 'editor' && report && line && <WorkEditor key={line.id} report={report} line={line} onSave={fact => saveLine(line, fact)} />}
      {screen.kind === 'connection' && <div className="mob41-body">
        <div className="mob41-heading"><h2>Связь</h2><p>{networkNames[network]}</p></div>
        <p>Ожидают доставки: {new Set(data.lines.filter(item => item.delivery === 'queued').map(item => item.report)).size}</p>
        <Button variant="tonal" onClick={() => sync()}>Синхронизировать</Button>
        {message && <Banner tone="info">{message}</Banner>}
      </div>}
      {screen.kind === 'profile' && <div className="mob41-body"><div className="mob41-heading"><h2>Профиль</h2><p>Сергей Мельников · монтажник</p></div></div>}
    </div>
    <nav className="mob41-nav" aria-label="Разделы приложения">
      {nav.filter(item => item.kind !== 'assignments' || variant === 'a').map(item =>
        <Button key={item.kind} variant={currentNav === item.kind ? 'tonal' : 'text'} aria-current={currentNav === item.kind ? 'page' : undefined}
          icon={<Icon icon={item.icon} size={24} />} onClick={() => selectRoot(item.kind)}>{item.name}</Button>,
      )}
    </nav>
    {choice && <ShiftDialog work={choice.work} date={choice.date} reports={data.reports.filter(item => item.site === choice.work.site && item.date === choice.date)}
      onClose={() => setChoice(undefined)} onSelect={shift => { transfer(choice.work, choice.date, shift); setChoice(undefined); }} />}
  </div>;
}
