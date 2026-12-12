import { useState, type Dispatch, type SetStateAction } from 'react';
import { Banner } from '@/shared/ui/Banner';
import { Button } from '@/shared/ui/Button';
import { Card } from '@/shared/ui/Card';
import { ConfirmDialog } from '@/shared/ui/ConfirmDialog';
import { DateField } from '@/shared/ui/DateField';
import { Select, SelectItem } from '@/shared/ui/Select';
import { TextField } from '@/shared/ui/TextField';
import { Apartment, Assignment as AssignmentIcon } from '@/shared/ui/icons';
import {
  date, employee, isoLabel, reportName, roles, sites, statusLabel, whole, works,
  type Assignment, type Demo, type Role, type Variant,
} from './model';

interface Props {
  demo: Demo;
  update: Dispatch<SetStateAction<Demo>>;
  variant: Variant;
  role: Role;
}

const blank = { work: 0, section: whole, plan: '' };
type Form = typeof blank;

export function Manager({ demo, update, variant, role }: Props) {
  const [site, setSite] = useState(sites[0]);
  const [day, setDay] = useState(date);
  const [mode, setMode] = useState<'list' | 'issue' | 'review' | 'acceptance'>('list');
  const [selected, setSelected] = useState('');
  const [form, setForm] = useState<Form>(blank);
  const [person, setPerson] = useState('');
  const [cancel, setCancel] = useState<Assignment>();
  const [message, setMessage] = useState('');
  const [editing, setEditing] = useState('');
  const allowed = role !== 'manager' || site === sites[0];
  const canAccept = role === 'manager' && allowed;
  const rows = demo.assignments.filter(row => row.site === site && row.day === day);
  const current = rows.find(row => row.id === selected);
  const work = works[form.work];
  const isWizard = variant === 'c';
  const isInline = variant === 'b';
  const valid = person === employee && Boolean(day) && (!form.plan || Number(form.plan) > 0);
  const closeForm = () => { setMode('list'); setEditing(''); };
  const changeContext = () => { closeForm(); setSelected(''); setMessage(''); };
  function openForm(row?: Assignment) {
    setForm(row ? { work: row.work, plan: row.plan, section: row.section } : blank);
    setPerson(row ? employee : '');
    setEditing(row?.id ?? '');
    setMode('issue');
    setMessage('');
  }
  function save() {
    if (!valid || !allowed) return;
    const id = editing || 'З-' + demo.serial;
    const row = { ...form, id, site, day, cancelled: false };
    update(previous => ({
      ...previous,
      serial: editing ? previous.serial : previous.serial + 1,
      assignments: editing ? previous.assignments.map(item => item.id === id ? row : item) : [...previous.assignments, row],
    }));
    setSelected(id);
    setMessage(editing ? 'Изменения сохранены.' : 'Задание выдано Ивану Соколову.');
    closeForm();
  }
  function toggleCancelled(row: Assignment) {
    update(previous => ({ ...previous, assignments: previous.assignments.map(item =>
      item.id === row.id ? { ...item, cancelled: !item.cancelled } : item) }));
    setMessage(row.cancelled ? 'Задание снова доступно монтажнику.' : 'Задание отменено.');
    setCancel(undefined);
  }
  const context = <div className="w63-fields">
    <Select label="Стройка" value={site} onValueChange={value => { setSite(value); changeContext(); }}>
      {sites.map(name => <SelectItem key={name} value={name}>{name}</SelectItem>)}
    </Select>
    <DateField label="Дата задания" value={day} onChange={value => { setDay(value); changeContext(); }} />
  </div>;
  const formCard = <Card title={mode === 'review' ? 'Проверьте задание' : editing ? 'Изменить задание' : 'Выдать дополнительное задание'}
    variant={isInline ? 'filled' : 'outlined'}>
    {mode === 'review'
      ? <dl className="w63-data">
        <dt>Кому</dt><dd>{person} · без назначения</dd>
        <dt>Где и когда</dt><dd>{site} · {isoLabel(day)}</dd>
        <dt>Работа</dt><dd>{work.title} · {form.section}</dd>
        <dt>Дневной объём</dt><dd>{form.plan ? form.plan + ' ' + work.unit : 'Не задан'}</dd>
      </dl>
      : <div className="w63-stack">
        <Select label="Монтажник" value={person} onValueChange={setPerson} placeholder="Выберите работающего монтажника">
          <SelectItem value={employee}>Иван Соколов · без назначения</SelectItem>
        </Select>
        {person && <p className="w63-muted">Получит доступ к этой работе на выбранную дату.</p>}
        <Select label="Вид работы" value={String(form.work)} onValueChange={value => setForm({ ...form, work: Number(value) })}>
          {works.map((item, index) => <SelectItem key={item.title} value={String(index)}>{item.title}</SelectItem>)}
        </Select>
        <Select label="Раздел" value={form.section} onValueChange={section => setForm({ ...form, section })}>
          <SelectItem value={whole}>{whole}</SelectItem>
          {site === sites[0] && <SelectItem value="Корпус 2">Корпус 2</SelectItem>}
        </Select>
        <TextField label={'Дневной объём, ' + work.unit + ' (необязательно)'} type="number" min="0.01" step="any"
          value={form.plan} onChange={event => setForm({ ...form, plan: event.target.value })} />
      </div>}
    <div className="w63-actions">
      <Button variant="text" onClick={mode === 'review' ? () => setMode('issue') : closeForm}>
        {mode === 'review' ? 'Назад к форме' : 'Отмена'}
      </Button>
      <Button disabled={!valid} onClick={isWizard && mode !== 'review' ? () => setMode('review') : save}>
        {isWizard && mode !== 'review' ? 'Проверить задание' : editing ? 'Сохранить задание' : 'Выдать задание'}
      </Button>
    </div>
  </Card>;
  const details = (row: Assignment) => <div className="w63-stack">
    <p>{employee} · без назначения</p>
    <p className="w63-muted">{row.section} · {row.plan ? row.plan + ' ' + works[row.work].unit : 'Объём не задан'}</p>
    <div className="w63-actions">
      {row.cancelled ? <Button variant="tonal" onClick={() => toggleCancelled(row)}>Восстановить задание</Button> : <>
        <Button variant="text" onClick={() => openForm(row)}>Изменить</Button>
        <Button variant="text" onClick={() => setCancel(row)}>Отменить задание</Button>
      </>}
    </div>
  </div>;
  const acceptance = Object.entries(demo.reports).filter(([, report]) =>
    report.site === site && report.status !== 'draft');
  const editingForm = mode === 'issue' || mode === 'review';
  return <section className="w63-app w63-web" aria-label="Управление заданиями">
    <header className="w63-appbar"><span>Учёт работ</span><span className="w63-muted">{roles[role]}</span></header>
    <div className="w63-content w63-stack">
      <div className="w63-heading">
        <h2 className="text-headline-small">{mode === 'acceptance' ? 'Приёмка отчётов' : 'Дополнительные задания'}</h2>
        <p className="w63-muted">
          {role === 'manager' ? 'Выдача в пределах действующего назначения менеджера.'
            : role === 'director' ? 'Дополнительные задания на любых стройках.' : 'Охват заданий на любых стройках по действующей паре прав.'}
        </p>
      </div>
      {context}
      {!allowed ? <Banner tone="error">У вас нет доступа к заданиям этой стройки.</Banner> : <>
        {message && <Banner tone="info">{message}</Banner>}
        {mode === 'acceptance' ? <>
          <Button variant="text" onClick={closeForm}>К заданиям</Button>
          {!acceptance.length && <p>Поданных отчётов пока нет.</p>}
          {acceptance.map(([key, report]) => <Card key={key} title={reportName(report)}>
            <div className="w63-stack">
              <p>{employee} · {report.hours} ч · {statusLabel[report.status]}</p>
              {report.ordinaryDelivery && <Banner tone="info">Назначение на стройку снято.</Banner>}
              {Object.values(report.facts).map(fact => <div key={fact.assignment?.id ?? fact.title}>
                <p>{fact.title} · {fact.amount} {fact.unit}</p>
                {fact.assignment && demo.assignments.find(item => item.id === fact.assignment?.id)?.cancelled &&
                  <p className="w63-muted">Задание {fact.assignment.id} отменено · факт доставлен по подтверждению</p>}
              </div>)}
              {report.status === 'submitted' && <Button onClick={() => update(previous => ({
                ...previous, reports: { ...previous.reports, [key]: { ...report, status: 'accepted' } },
              }))}>Принять отчёт</Button>}
            </div>
          </Card>)}
        </> : <>
          <div className="w63-actions">
            {!editingForm && <Button onClick={() => openForm()}>Новое задание</Button>}
            {canAccept && !editingForm && <Button variant="outlined" onClick={() => setMode('acceptance')}>Приёмка отчётов</Button>}
          </div>
          {variant === 'a' ? <div className="w63-split">
            <Card title="Задания на дату" icon={AssignmentIcon}>
              <div className="w63-list">
                {rows.length ? rows.map(row => <Button key={row.id} variant={row.id === selected ? 'tonal' : 'text'}
                  onClick={() => { closeForm(); setSelected(row.id); }}>
                  {works[row.work].title}{row.cancelled && ' · Отменено'}
                </Button>) : <p className="w63-muted">Заданий на эту дату нет.</p>}
              </div>
            </Card>
            {editingForm ? formCard : current && <Card data-testid="manager-detail" title={works[current.work].title}>{details(current)}</Card>}
          </div> : <>
            {editingForm && formCard}
            {(!editingForm || isInline) && <div className={isInline ? 'w63-cards' : 'w63-stack'}>
              {rows.map(row => <Card key={row.id} data-testid={"manager-" + row.id} icon={Apartment} title={works[row.work].title} variant={isInline ? 'outlined' : 'elevated'}>
                {row.cancelled && <p className="w63-muted">Отменено</p>}
                {details(row)}
              </Card>)}
              {!rows.length && !editingForm && <p className="w63-muted">Заданий на эту дату нет.</p>}
            </div>}
          </>}
        </>}
      </>}
    </div>
    <ConfirmDialog open={Boolean(cancel)} onOpenChange={open => { if (!open) setCancel(undefined); }}
      title="Отменить задание?" confirmLabel="Отменить задание" cancelLabel="Оставить задание"
      description="После обновления выдачи задание исчезнет у монтажника. Факт, уже сохранённый в Field, может быть доставлен по подтверждению, выданному до отмены, если допуск действует и период открыт."
      onConfirm={() => { if (cancel) toggleCancelled(cancel); }} />
  </section>;
}
