import { useState, type CSSProperties, type Dispatch, type SetStateAction } from 'react';
import { Banner } from '@/shared/ui/Banner';
import { Button } from '@/shared/ui/Button';
import { Card } from '@/shared/ui/Card';
import { Icon } from '@/shared/ui/Icon';
import { Apartment, Assignment as AssignmentIcon, DateRange, Info, List, Person } from '@/shared/ui/icons';
import { Select, SelectItem } from '@/shared/ui/Select';
import { TextField } from '@/shared/ui/TextField';
import {
  date, failures, isoLabel, keyFor, ordinaryReport, reportName, sites, statusLabel, works,
  type Assignment, type Demo, type Fact, type Reply, type Report, type Shift, type Variant,
} from './model';

interface Props {
  demo: Demo;
  update: Dispatch<SetStateAction<Demo>>;
  variant: Variant;
  field: boolean;
  reply: Reply;
  ordinary: boolean;
  themeStyle: CSSProperties;
}
type Screen = 'assignments' | 'report' | 'reports' | 'sync' | 'profile' | 'choose';
const sectionLabel = { assignments: 'Мои задания', report: 'Сменный отчёт', reports: 'Отчёты',
  sync: 'Связь', profile: 'Профиль', choose: 'Выбор работ' };
const manual: Fact = { title: works[2].title, unit: works[2].unit, amount: '' };
const positive = (value: string) => Number(value) > 0;
const createFact = (assignment: Assignment): Fact => ({
  assignment, title: works[assignment.work].title, unit: works[assignment.work].unit, amount: '',
});

export function Worker({ demo, update, variant, field, reply, ordinary, themeStyle }: Props) {
  const [day, setDay] = useState(date);
  const [shift, setShift] = useState<Shift>('day');
  const [screen, setScreen] = useState<Screen>('assignments');
  const [edit, setEdit] = useState<Report>();
  const [focus, setFocus] = useState('');
  const [review, setReview] = useState(false);
  const [notice, setNotice] = useState('');
  const [conflict, setConflict] = useState(false);
  const [inspect, setInspect] = useState('');
  const [picker, setPicker] = useState(false);
  const offline = field && reply === 'offline';
  const compact = variant === 'b';
  const guided = variant === 'c';
  const active = (field ? demo.snapshot : demo.assignments).filter(row => !row.cancelled && row.day === day);
  const groups = [...new Set(active.map(row => row.site))];
  const pendingItems = Object.entries(demo.queue);
  const editKey = edit && keyFor(edit.site, edit.day, edit.shift);
  const matches = (site: string, selectedDay: string) =>
    (field ? demo.snapshot : demo.assignments).filter(row => !row.cancelled && row.site === site && row.day === selectedDay);
  const existing = (site: string) => {
    const key = keyFor(site, day, shift);
    return (field ? demo.queue[key]?.report : undefined) ?? demo.reports[key];
  };
  function navigate(next: Screen) {
    setScreen(next);
    setFocus('');
    setReview(false);
    setNotice('');
    setConflict(false);
    setPicker(false);
  }
  function reportFor(site: string) {
    const key = keyFor(site, day, shift);
    return (editKey === key ? edit : undefined) ?? existing(site) ?? {
      site, day, shift, hours: '', facts: {}, status: 'draft',
    } satisfies Report;
  }
  function open(site: string, assignment?: Assignment, ordinaryEntry = false) {
    const report = reportFor(site);
    setEdit(assignment && report.status === 'draft' ? {
      ...report, facts: { ...report.facts, [assignment.id]: report.facts[assignment.id] ?? createFact(assignment) },
    } : report);
    setFocus(assignment?.id ?? '');
    setNotice('');
    setConflict(false);
    setReview(false);
    setScreen(compact && assignment ? 'assignments' : guided && !assignment && !ordinaryEntry && matches(site, day).length > 0 && report.status === 'draft' ? 'choose' : 'report');
  }
  function add(row: Assignment) {
    if (!edit || edit.facts[row.id]) return;
    setEdit({ ...edit, facts: { ...edit.facts, [row.id]: createFact(row) } });
  }
  function changeFact(id: string, amount: string) {
    if (edit) setEdit({ ...edit, facts: { ...edit.facts, [id]: { ...edit.facts[id], amount } } });
  }
  function mayEdit(report: Report, fact: Fact) {
    return !fact.assignment || matches(report.site, report.day).some(row => row.id === fact.assignment?.id);
  }
  function store(submit = false) {
    if (!edit || !editKey || !positive(edit.hours)) return;
    const priorFacts = demo.queue[editKey]?.report.facts ?? demo.reports[editKey]?.facts ?? {};
    const facts = { ...priorFacts, ...Object.fromEntries(Object.entries(edit.facts)
      .filter(([, fact]) => positive(fact.amount) && mayEdit(edit, fact))) };
    if (!Object.keys(facts).length) return;
    const report: Report = { ...edit, facts, status: submit ? 'submitted' : 'draft' };
    if (!field && reply === 'conflict') {
      setScreen('report'); setReview(false); setConflict(true);
      setNotice('Отчёт изменился. Введённые часы и объёмы остались в редакторе.');
      return;
    }
    update(previous => field ? { ...previous, queue: { ...previous.queue, [editKey]: { report } } }
      : { ...previous, reports: { ...previous.reports, [editKey]: report } });
    setEdit(report);
    setReview(false);
    setNotice(field ? 'Факт сохранён на устройстве.' : submit ? 'Отчёт подан на приёмку.' : 'Отчёт сохранён.');
  }
  function refreshOrSync() {
    if (offline) return;
    update(previous => {
      const snapshot = reply === 'unsupported' ? previous.snapshot : previous.assignments.filter(row => !row.cancelled);
      const queue = { ...previous.queue };
      const reports = { ...previous.reports };
      for (const [key, pending] of Object.entries(queue)) {
        // The ordinary v1 queue keeps its original protocol if the extended capability is absent.
        if (reply === 'online' || (reply === 'unsupported' && pending.report.ordinaryDelivery)) {
          reports[key] = { ...pending.report, facts: { ...reports[key]?.facts, ...pending.report.facts } };
          delete queue[key];
        } else if (reply !== 'offline') {
          queue[key] = { ...pending, failure: reply };
        }
      }
      return { ...previous, snapshot, queue, reports };
    });
    setNotice(reply === 'online' && pendingItems.length ? 'Выдача обновлена. Сохранённый факт доставлен.' : reply === 'unsupported' ? 'Доступен только обычный обмен.' : 'Выдача обновлена.');
  }
  function viewReport(report: Report) {
    navigate('report');
    setEdit(report);
    setDay(report.day);
    setShift(report.shift);
  }
  const header = (label: string, note?: string) => <div className="w63-heading">
    <h2 className="text-headline-small">{label}</h2>
    {note && <p className="w63-muted">{note}</p>}
  </div>;
  const chooseShift = <div className="w63-fields">
    <Select label="Дата" value={day} onValueChange={value => { setDay(value); navigate('assignments'); }}>
      {[...new Set([date, ...(field ? demo.snapshot : demo.assignments).map(row => row.day)])].sort()
        .map(value => <SelectItem key={value} value={value}>{isoLabel(value)}</SelectItem>)}
    </Select>
    <Select label="Смена" value={shift} onValueChange={value => { setShift(value as Shift); navigate('assignments'); }}>
      <SelectItem value="day">Дневная</SelectItem><SelectItem value="night">Ночная</SelectItem>
    </Select>
  </div>;
  const factField = (id: string, fact: Fact) => <TextField key={id}
    label={'Факт, ' + fact.unit} aria-label={'Факт · ' + fact.title + ', ' + fact.unit} value={fact.amount}
    type="number" min="0.01" step="any" onChange={event => changeFact(id, event.target.value)} />;
  const hoursField = edit && <TextField label="Часы за смену" type="number" min="0.01" max="24" step="any"
    value={edit.hours} onChange={event => setEdit({ ...edit, hours: event.target.value })} />;
  const canWrite = Boolean(edit?.status === 'draft' && positive(edit.hours) && Number(edit.hours) <= 24 &&
    Object.values(edit.facts).some(fact => positive(fact.amount) && mayEdit(edit, fact)));
  const note = notice && <Banner tone={conflict ? 'error' : 'info'}>{notice}</Banner>;
  const scope = (site: string) => ordinary || site === sites[1]
    ? 'Обычное назначение · можно добавить работу из справочника.'
    : 'Разовый доступ · доступны ваши выданные работы на эту дату.';
  const assignmentCaption = (row: Assignment) => <p className="w63-muted">
    {row.section} · {row.plan ? 'План ' + row.plan + ' ' + works[row.work].unit : 'Плановый объём не задан'}
  </p>;
  const rowAction = (row: Assignment) => <Button variant="tonal" onClick={() => open(row.site, row)}>
    {existing(row.site)?.facts[row.id] ? 'Открыть факт' : 'В отчёт'}
  </Button>;
  const saveButton = (label: string) => <Button disabled={!canWrite} onClick={() => store()}>{label}</Button>;
  const nav = <nav className="w63-nav" aria-label="Разделы монтажника">
    <Button variant={screen === 'reports' || screen === 'report' ? 'tonal' : 'text'} onClick={() => navigate('reports')}>{field && <Icon icon={List} size={20} />}<span>Отчёты</span></Button>
    <Button variant={screen === 'assignments' || screen === 'choose' ? 'tonal' : 'text'} onClick={() => navigate('assignments')}>
      <Icon icon={field ? DateRange : AssignmentIcon} size={20} /> <span>{field ? 'Задания' : 'Мои задания'}</span>
    </Button>
    {field && <>
      <Button variant={screen === 'sync' ? 'tonal' : 'text'} onClick={() => navigate('sync')}><Icon icon={Info} size={20} /><span>Связь{pendingItems.length ? ' · ' + pendingItems.length : ''}</span></Button>
      <Button variant={screen === 'profile' ? 'tonal' : 'text'} onClick={() => navigate('profile')}><Icon icon={Person} size={20} /> <span>Профиль</span></Button>
    </>}
  </nav>;
  const allReports = { ...demo.reports, ...(field ? Object.fromEntries(pendingItems.map(([key, item]) => [key, item.report])) : {}) };
  return <section className={'w63-app ' + (field ? 'w63-field' : 'w63-web')} style={field ? themeStyle : undefined}
    aria-label={field ? 'BHS.CRG Field' : 'Монтажник · веб'}>
    <header className="w63-appbar"><span>{field ? 'BHS.CRG Field' : 'Учёт работ'}</span>
      {field && <span className="w63-muted">{offline ? 'Без сети' : 'В сети'}</span>}</header>
    {!field && nav}
    <div key={screen} className="w63-content w63-stack">
      {screen === 'assignments' && <>
        {header(sectionLabel.assignments)}
        {chooseShift}
        {field && offline && <p className="w63-muted">Показаны задания, сохранённые на устройстве.</p>}
        {note}
        {!groups.length && <p>На эту дату заданий нет.</p>}
        {groups.map(site => {
          const rows = active.filter(row => row.site === site);
          return <Card key={site} title={site} icon={Apartment} variant={guided ? 'elevated' : 'outlined'}>
            <div className="w63-stack">
              <p className="w63-muted">{scope(site)}</p>
              {guided ? <>
                <ul className="w63-worklist">{rows.map(row => <li key={row.id}>{works[row.work].title} {assignmentCaption(row)}</li>)}</ul>
                <Button onClick={() => open(site)}>Открыть смену</Button>
              </> : rows.map(row => compact ? <Card key={row.id} data-testid={"assignment-" + row.id} title={works[row.work].title} variant="elevated">
                <div className="w63-stack">
                  {assignmentCaption(row)}
                  {focus === row.id && edit?.facts[row.id] && edit.status === 'draft' ? <>
                    <p className="w63-muted">{reportName(edit)}</p>
                    {factField(row.id, edit.facts[row.id])}
                    {hoursField}
                    <div className="w63-actions">
                      {saveButton(field ? 'Сохранить на устройстве' : 'Сохранить факт')}
                      <Button variant="text" onClick={() => setScreen('report')}>Весь отчёт</Button>
                      <Button variant="text" onClick={() => setFocus('')}>Свернуть</Button>
                    </div>
                  </> : rowAction(row)}
                </div>
              </Card> : <div key={row.id} data-testid={"assignment-" + row.id} className="w63-row">
                <div><p>{works[row.work].title}</p>{assignmentCaption(row)}</div>{rowAction(row)}
              </div>)}
            </div>
          </Card>;
        })}
      </>}
      {screen === 'choose' && edit && <>
        {header('Работы на смену', reportName(edit))}
        <p className="w63-muted">{scope(edit.site)}</p>
        {matches(edit.site, edit.day).map(row => <Card key={row.id} data-testid={"assignment-" + row.id} title={works[row.work].title}>
          <div className="w63-actions">{assignmentCaption(row)}
            <Button variant="tonal" disabled={Boolean(edit.facts[row.id])} onClick={() => add(row)}>
              {edit.facts[row.id] ? 'В отчёте' : 'Выбрать'}
            </Button>
          </div>
        </Card>)}
        <div className="w63-actions">
          <Button variant="text" onClick={() => navigate('assignments')}>К заданиям</Button>
          <Button disabled={!Object.keys(edit.facts).length} onClick={() => setScreen('report')}>Ввести факт</Button>
        </div>
      </>}
      {screen === 'report' && edit && <>
        <Button variant="text" onClick={() => navigate('assignments')}>К заданиям</Button>
        {header(review ? 'Сверка отчёта' : sectionLabel.report, reportName(edit))}
        <p className="w63-muted">{scope(edit.site)} · {statusLabel[edit.status]}</p>
        {note}
        {conflict && <Button variant="outlined" onClick={() => {
          setConflict(false); setNotice('Отчёт перечитан. Ваш ввод сохранён.');
        }}>Перечитать отчёт</Button>}
        <Card title="За смену" variant="filled">
          {review || edit.status !== 'draft' ? <p>{edit.hours} ч</p> : hoursField}
        </Card>
        {Object.entries(edit.facts).map(([id, fact]) => <Card key={id} title={fact.title}>
          <div className="w63-stack">
            {fact.assignment && <p className="w63-muted">
              {fact.assignment.id} · {fact.assignment.section}
              {!matches(edit.site, edit.day).some(row => row.id === id) && ' · Задание отменено'}
            </p>}
            {review || edit.status !== 'draft' || !mayEdit(edit, fact)
              ? <p>{fact.amount ? fact.amount + ' ' + fact.unit : 'Факт ещё не введён'}</p>
              : factField(id, fact)}
          </div>
        </Card>)}
        {edit.status === 'draft' && (review
          ? <div className="w63-actions"><Button variant="text" onClick={() => setReview(false)}>К вводу факта</Button>
            {saveButton(field ? 'Сохранить на устройстве' : 'Сохранить отчёт')}</div>
          : <div className="w63-actions">
            {guided ? <Button disabled={!canWrite} onClick={() => setReview(true)}>Сверить отчёт</Button>
              : saveButton(field ? 'Сохранить на устройстве' : 'Сохранить отчёт')}
            {!field && demo.reports[editKey ?? '']?.status === 'draft' &&
              <Button variant="tonal" disabled={!canWrite} onClick={() => store(true)}>Подать отчёт</Button>}
            {(ordinary || edit.site === sites[1]) && <Button variant="outlined" disabled={Boolean(edit.facts.manual)}
              onClick={() => setEdit({ ...edit, facts: { ...edit.facts, manual } })}>Добавить работу из справочника</Button>}
          </div>)}
        {field && !offline && editKey && !demo.queue[editKey] && demo.reports[editKey]?.status === 'draft' &&
          <Button variant="tonal" onClick={() => {
            update(previous => ({ ...previous, reports: { ...previous.reports, [editKey]: { ...previous.reports[editKey], status: 'submitted' } } }));
            setEdit({ ...demo.reports[editKey], status: 'submitted' }); setNotice('Отчёт подан на приёмку.');
          }}>Подать отчёт</Button>}
      </>}
      {screen === 'reports' && <>
        {header(sectionLabel.reports)}
        <Button variant="outlined" onClick={() => setPicker(value => !value)}>Выбрать стройку для обычного ввода</Button>
        {picker && <Card title="Стройки по назначениям">
          <div className="w63-actions">{(ordinary ? sites : [sites[1]]).map(site =>
            <Button key={site} variant="tonal" onClick={() => open(site, undefined, true)}>{site}</Button>)}</div>
        </Card>}
        {!Object.keys(allReports).length && <p className="w63-muted">Сохранённых отчётов пока нет.</p>}
        {Object.entries(allReports).map(([key, report]) => <Card key={key} title={reportName(report)}>
          <div className="w63-actions"><p>{statusLabel[report.status]} · Работ в отчёте — {Object.keys(report.facts).length}</p>
            <Button variant="tonal" onClick={() => viewReport(report)}>Открыть отчёт</Button></div>
        </Card>)}
      </>}
      {screen === 'sync' && <>
        {header('Синхронизация', offline ? 'Сохранённые операции ждут подключения.' : 'Можно обновить задания и отправить факты.')}
        {note}
        <Button disabled={offline} onClick={refreshOrSync}>Синхронизировать</Button>
        {!pendingItems.length && <p>Очередь пуста.</p>}
        {pendingItems.map(([key, { report, failure }]) => <Card key={key} title={reportName(report)}>
          <div className="w63-stack">
            <p>{report.ordinaryDelivery ? 'Обычная очередь Field v1' : 'Факт из задания'}</p>
            {failure && <Banner tone={failure === 'unsupported' ? 'info' : 'error'}>{failures[failure]}</Banner>}
            <Button variant="tonal" onClick={() => setInspect(inspect === key ? '' : key)}>
              {inspect === key ? 'Свернуть ввод' : 'Посмотреть сохранённый ввод'}
            </Button>
            {inspect === key && <div className="w63-stack">
              <p>Часы за смену · {report.hours} ч</p>
              {Object.values(report.facts).map(fact => <p key={fact.assignment?.id ?? fact.title}>{fact.title} · {fact.amount} {fact.unit}</p>)}
            </div>}
            {failure === 'conflict' && <Button variant="outlined" onClick={() => {
              update(previous => ({ ...previous, queue: { ...previous.queue, [key]: {
                report: { ...report, facts: { ...previous.reports[key]?.facts, ...report.facts } },
              } } }));
              setNotice('Отчёт перечитан. Факт доступен для повторной отправки.');
            }}>Перечитать отчёт</Button>}
          </div>
        </Card>)}
        <details className="w63-example">
          <summary>Проверить очередь прежнего Field v1</summary>
          <p>Обычный факт сохранён до снятия назначения. На эту же дату выдано разовое задание на другую работу.</p>
          <Button variant="outlined" onClick={() => {
            const report = ordinaryReport();
            const key = keyFor(report.site, report.day, report.shift);
            update(previous => previous.queue[key] || previous.reports[key] ? previous
              : { ...previous, queue: { ...previous.queue, [key]: { report } } });
          }}>Подготовить обычный факт</Button>
        </details>
      </>}
      {screen === 'profile' && <>
        {header('Профиль', 'Иван Соколов · Монтажник')}
        <Card title="Стройки по назначениям">{ordinary ? sites.join(' · ') : sites[1]}</Card>
      </>}
    </div>
    {field && nav}
  </section>;
}
