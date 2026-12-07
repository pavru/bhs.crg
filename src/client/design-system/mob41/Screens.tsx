import { useState } from 'react';
import { Banner } from '@/shared/ui/Banner';
import { Button, IconButton } from '@/shared/ui/Button';
import { Card } from '@/shared/ui/Card';
import { DateField } from '@/shared/ui/DateField';
import { EmptyState } from '@/shared/ui/EmptyState';
import { Icon } from '@/shared/ui/Icon';
import { Add, ArrowForward, CalendarMonth, Checklist, CloudOff, DarkMode, EditNote, LocationOn, Refresh, Schedule } from '@/shared/ui/icons';
import { LIST_CONTAINER, ListItem } from '@/shared/ui/ListItem';
import { Modal, ModalExit } from '@/shared/ui/Modal';
import { StatusText } from '@/shared/ui/StatusText';
import { TextField } from '@/shared/ui/TextField';
import { assignments, lineKey, shortDate, shiftIds, shifts, siteIds, sites, today, type DemoData, type Line, type Network, type Report, type Shift, type Variant, type Work } from './sample';

const captions = { draft: 'Черновик', submitted: 'Подан', accepted: 'Принят' } as const;
const tones = { draft: 'neutral', submitted: 'primary', accepted: 'success' } as const;
const shiftIcon = { day: Schedule, night: DarkMode } as const;

export function ReportStatus({ report }: { report: Report }) {
  return <StatusText tone={tones[report.status]}>{captions[report.status]}</StatusText>;
}

export function ReportList({ reports, variant, onOpen, onAssignments }: {
  reports: Report[]; variant: Variant; onOpen: (report: Report) => void; onAssignments: () => void;
}) {
  return <div className="mob41-body">
    <div className="mob41-heading">
      <h2>Мои отчёты</h2>
      {variant === 'b' && <Button variant="tonal" icon={<Icon icon={CalendarMonth} />} onClick={onAssignments}>Задания на дату</Button>}
    </div>
    <ul className="mob41-card-list" aria-label="Сменные отчёты">
      {reports.map(report => <li key={report.id}>
        <Card variant="outlined" flush>
          <div className={LIST_CONTAINER}>
            <ListItem headline={shifts[report.shift].label} icon={shiftIcon[report.shift]}
              supporting={<>{sites[report.site].title} · {shortDate(report.date)}<br /><ReportStatus report={report} /></>}
              onClick={() => onOpen(report)} data-testid={report.id} />
          </div>
        </Card>
      </li>)}
    </ul>
    {variant === 'c' && <Button variant="text" icon={<Icon icon={Checklist} />} onClick={onAssignments}>Все мои задания</Button>}
  </div>;
}

export function AssignmentsScreen({ data, network, report, onDay, onRefresh, onTransfer, onBrowse, message }: {
  data: DemoData; network: Network; report?: Report; onDay: (day: string) => void; onRefresh: () => void;
  onTransfer: (work: Work, date: string) => void; onBrowse: () => void; message: string;
}) {
  const day = report?.date ?? data.day;
  const snapshot = data.snapshots[day];
  const groups = (report ? [report.site] : siteIds).map(site => {
    const date = day === 'today' ? sites[site].today : day;
    return { site, date, work: snapshot === undefined ? [] : assignments(site, date, snapshot) };
  });
  const empty = groups.every(group => !group.work.length);
  return <div className="mob41-body">
    {report ? <div className="mob41-heading">
      <h2>Из задания</h2>
      <p>{sites[report.site].title} · {shortDate(report.date)} · {shifts[report.shift].label}</p>
    </div> : <div className="mob41-heading">
      <h2>Мои задания</h2>
      <p>{day === 'today' ? 'Сегодня по местному времени стройки' : `Задания на ${shortDate(day)}`}</p>
    </div>}
    {!report && <div className="mob41-datebar">
      <Button variant={day === 'today' ? 'tonal' : 'outlined'} aria-pressed={day === 'today'} onClick={() => onDay('today')}>Сегодня</Button>
      <DateField label="Дата заданий" value={day === 'today' ? today : day} today={today} onChange={value => onDay(value || 'today')} />
      <IconButton icon={Refresh} label="Обновить задания" onClick={onRefresh} />
    </div>}
    {message && <Banner tone="info">{message}</Banner>}
    {network !== 'online' && snapshot !== undefined && <Banner tone="info" icon={CloudOff}>
      {network === 'offline' ? 'Нет связи' : 'Выдача заданий недоступна'} · сохранённая копия, 08:15
    </Banner>}
    {empty && <EmptyState icon={<Icon icon={snapshot === undefined ? CloudOff : CalendarMonth} />}
      title={snapshot === undefined ? 'Эта дата ещё не загружена' : 'Заданий на эту дату нет'}
      description={snapshot === undefined ? 'Подключитесь к сети, чтобы загрузить задания.' : undefined} />}
    {!empty && groups.filter(group => group.work.length).map(group => <section key={group.site} className="mob41-group">
      <div className="mob41-site">
        <span aria-hidden className="mob41-glyph"><Icon icon={LocationOn} size={20} /></span>
        <div><h3>{sites[group.site].title}</h3><p>{sites[group.site].city} · {shortDate(group.date)}</p></div>
      </div>
      <ul className="mob41-card-list">
        {group.work.map(work => {
          const targets = report ? [report] : data.reports.filter(item => item.site === work.site && item.date === group.date);
          const linked = targets.some(target => data.lines.some(line => line.id === lineKey(target, work)));
          const label = linked ? 'Открыть строку' : report ? 'Выбрать' : 'В отчёт';
          return <li key={work.id}>
            <Card variant="outlined">
              <article aria-label={work.title} className="mob41-work">
                <h4>{work.title}</h4>
                <p>{work.section} · {work.unit}</p>
                <div className="mob41-work-footer">
                  {work.plan ? <span>Дневной объём <strong>{work.plan} {work.unit}</strong></span> : <span>Объём не задан</span>}
                  <Button variant="tonal" aria-label={`${label}: ${work.title}`} trailingIcon={<Icon icon={ArrowForward} />}
                    onClick={() => onTransfer(work, group.date)}>{label}</Button>
                </div>
              </article>
            </Card>
          </li>;
        })}
      </ul>
    </section>)}
    {report && <Button icon={<Icon icon={Checklist} />} onClick={onBrowse}>Все мои задания</Button>}
  </div>;
}

export function ShiftDialog({ work, date, reports, onSelect, onClose }: {
  work: Work; date: string; reports: Report[]; onSelect: (shift: Shift) => void; onClose: () => void;
}) {
  return <Modal open onOpenChange={open => { if (!open) onClose(); }} title="Выберите смену" nothingToLose question footer={<ModalExit />}>
    <div className="grid gap-3">
      <p className="text-body-medium text-on-surface-variant">{sites[work.site].title} · начало {shortDate(date)}</p>
      {shiftIds.map(shift => {
        const report = reports.find(item => item.shift === shift);
        return <ListItem key={shift} headline={shifts[shift].label} icon={shiftIcon[shift]}
          supporting={<>{shifts[shift].time}<br />{report ? <ReportStatus report={report} /> : 'Новый черновик'}</>}
          onClick={() => onSelect(shift)} />;
      })}
    </div>
  </Modal>;
}

export function ReportScreen({ report, lines, variant, network, blockedTransfer, message, onPick, onManual, onLine, onSync, onSubmit }: {
  report: Report; lines: Line[]; variant: Variant; network: Network; blockedTransfer: boolean; message: string;
  onPick: () => void; onManual: () => void; onLine: (line: Line) => void; onSync: () => void; onSubmit: () => void;
}) {
  const draft = report.status === 'draft';
  const queued = lines.some(line => line.delivery === 'queued');
  const unfinished = lines.some(line => line.fact === null);
  return <div className="mob41-body">
    <div className="mob41-heading">
      <div><h2>{shifts[report.shift].label}</h2><p>{sites[report.site].title} · начало {shortDate(report.date)} · {shifts[report.shift].time}</p></div>
      <ReportStatus report={report} />
    </div>
    {report.status === 'submitted' && <Banner tone="info">{blockedTransfer ? 'Отчёт подан. Добавить работу из задания в эту смену нельзя.' : 'Отчёт подан и ожидает приёмки.'}</Banner>}
    {report.status === 'accepted' && <Banner tone="success">Отчёт принят. Работы доступны для просмотра.</Banner>}
    {queued && <Banner tone="info">{network === 'rollback' ? 'Факт сохранён на телефоне. Сервер пока не поддерживает передачу задания, подача ждёт синхронизации.' : 'Факт сохранён на телефоне. Ожидается синхронизация.'}</Banner>}
    {message && <Banner tone="info">{message}</Banner>}
    <div className="mob41-heading">
      <h3>Работы</h3>
      {draft && <div className="mob41-actions">
        <Button variant={variant === 'c' ? 'outlined' : 'tonal'} icon={<Icon icon={Add} />} onClick={onManual}>Выбрать работу</Button>
        {variant === 'c' && <Button variant="tonal" icon={<Icon icon={Checklist} />} onClick={onPick}>Из задания</Button>}
      </div>}
    </div>
    {lines.length ? <Card variant="outlined" flush>
      <div className={LIST_CONTAINER} aria-label="Работы отчёта">
        {lines.map(line => <ListItem key={line.id} headline={line.work.title} icon={EditNote}
          supporting={line.fact === null ? 'Объём не введён' : `${line.fact} ${line.work.unit} · ${line.work.section}`}
          onClick={() => onLine(line)} data-testid="report-line" />)}
      </div>
    </Card> : <p className="mob41-muted">В этой смене ещё нет работ.</p>}
    {draft && <div className="mob41-actions">
      {queued && <Button variant="outlined" onClick={onSync}>Синхронизировать</Button>}
      <Button variant="filled" disabled={!lines.length || unfinished || queued} onClick={onSubmit}>Подать отчёт</Button>
    </div>}
  </div>;
}

export function WorkEditor({ line, report, onSave }: {
  line: Line; report: Report; onSave: (fact: string) => void;
}) {
  const [fact, setFact] = useState(line.fact ?? '');
  const [error, setError] = useState('');
  const editable = report.status !== 'accepted';
  return <form className="mob41-body" onSubmit={event => {
    event.preventDefault();
    const trimmed = fact.trim();
    if (!/^\d+(?:[.,]\d{1,4})?$/.test(trimmed) || Number(trimmed.replace(',', '.')) <= 0) {
      setError('Введите объём больше нуля');
      return;
    }
    onSave(trimmed);
  }}>
    <div className="mob41-heading"><h2>{line.work.title}</h2><p>{sites[report.site].title} · {shortDate(report.date)} · {shifts[report.shift].label}</p></div>
    <Card variant="outlined">
      <dl className="mob41-work-meta">
        <div><dt>Раздел</dt><dd>{line.work.section}</dd></div>
        <div><dt>Единица</dt><dd>{line.work.unit}</dd></div>
        {line.work.plan && <div><dt>Дневной объём</dt><dd>{line.work.plan} {line.work.unit}</dd></div>}
      </dl>
    </Card>
    <TextField label="Объём" value={fact} inputMode="decimal" readOnly={!editable} error={error}
      hint={`Фактически выполнено, ${line.work.unit}`} onChange={event => { setFact(event.target.value); setError(''); }} />
    {editable && <Button type="submit" variant="filled" fullWidth>Сохранить работу</Button>}
  </form>;
}
