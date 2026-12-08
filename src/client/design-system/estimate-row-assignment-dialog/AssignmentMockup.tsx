import { useRef, useState } from 'react';
import { useMedia } from '@/shared/hooks/useMedia';
import { Banner } from '@/shared/ui/Banner';
import { Button } from '@/shared/ui/Button';
import { Checkbox } from '@/shared/ui/Checkbox';
import { ConfirmDialog } from '@/shared/ui/ConfirmDialog';
import { Icon } from '@/shared/ui/Icon';
import { Add } from '@/shared/ui/icons';
import { Modal, ModalExit, ModalPrimary } from '@/shared/ui/Modal';
import { PageHeader } from '@/shared/ui/PageHeader';
import { Select, SelectItem } from '@/shared/ui/Select';
import { StatusText } from '@/shared/ui/StatusText';
import { TextField } from '@/shared/ui/TextField';
import { WindowStep } from '@/shared/ui/WindowStep';
import { newLocalId } from '@/shared/utils/localId';
import { AssignmentCard, QuantityFields, type EditorProps } from './AssignmentFields';
import { assignment, caption, initialAssignments, preview, source, types, type Assignment, type Scenario, type WorkType } from './fixtures';

type Variant = 'a' | 'b' | 'c';
const names: Record<Variant, string> = {
  a: 'А · Раскрытые назначения',
  b: 'Б · Список и редактор',
  c: 'В · Состав, объёмы, проверка',
};

export function AssignmentMockup({ variant }: { variant: Variant }) {
  const [scenario, setScenario] = useState<Scenario>('single');
  const [open, setOpen] = useState(false);
  const [message, setMessage] = useState('');
  const [directory, setDirectory] = useState(types);
  return <main className="mx-auto max-w-screen-lg space-y-5 p-4 text-on-surface md:p-6">
    <PageHeader title="Сопоставление строки сметы" subtitle={names[variant]} />
    <nav aria-label="Варианты компоновки" className="flex flex-wrap gap-2">
      {Object.entries(names).map(([id, name]) => (
        <a key={id} href={`?page=${id}&theme=${document.documentElement.dataset.theme}`}
          aria-current={id === variant ? 'page' : undefined}
          className="focus-ring rounded-full px-3 py-2 text-label-large text-primary aria-[current=page]:bg-secondary-container">
          {name}
        </a>
      ))}
    </nav>
    <div className="flex flex-wrap items-center gap-3">
      <Select variant="chip" emptyItem="Сценарий" aria-label="Сценарий макета" value={scenario}
        onValueChange={value => { setScenario(value as Scenario); setMessage(''); }}>
        <SelectItem value="single">Один вид работы</SelectItem>
        <SelectItem value="suggested">Подставлено из шаблона</SelectItem>
        <SelectItem value="error">Не хватает явного объёма</SelectItem>
        <SelectItem value="conflict">Справочник изменился перед записью</SelectItem>
      </Select>
      <Button variant="filled" onClick={() => { setMessage(''); setOpen(true); }}>Открыть строку 2</Button>
    </div>
    <p className="text-body-medium text-on-surface-variant">Вымышленные данные. Действия работают внутри макета.</p>
    {message && <Banner tone="success">{message}</Banner>}
    {open && <RowDialog variant={variant} scenario={scenario} directory={directory}
      onCreate={type => setDirectory(current => [...current, type])}
      onClose={() => setOpen(false)} onDone={text => { setMessage(text); setOpen(false); }} />}
  </main>;
}

function SourceRow({ remembered, onClear }: { remembered: boolean; onClear: () => void }) {
  return <section aria-label="Исходная позиция" className="min-w-0 space-y-1 rounded-md bg-surface-container px-3 py-2">
    <p className="font-mono text-body-small text-on-surface-variant">{source.code}</p>
    <p className="break-words text-body-medium">{source.name}</p>
    <p className="text-body-small tabular-nums text-on-surface-variant">{source.quantity} {source.unit} · ред. 2</p>
    {remembered && <div className="flex flex-wrap items-center gap-2">
      <StatusText tone="quiet">Подставлено из шаблона</StatusText>
      <Button onClick={onClear}>Отменить подстановку</Button>
    </div>}
  </section>;
}

function RowDialog({ variant, scenario, directory, onCreate, onClose, onDone }: {
  variant: Variant;
  scenario: Scenario;
  directory: readonly WorkType[];
  onCreate: (type: WorkType) => void;
  onClose: () => void;
  onDone: (message: string) => void;
}) {
  const [rows, setRows] = useState(() => initialAssignments(scenario));
  const [selected, setSelected] = useState(1);
  const [focus, setFocus] = useState<number | null>(null);
  const [group, setGroup] = useState('');
  const [remember, setRemember] = useState(true);
  const [dirty, setDirty] = useState(false);
  const [creating, setCreating] = useState(false);
  const [removing, setRemoving] = useState(false);
  const [smallEdit, setSmallEdit] = useState(false);
  const [stage, setStage] = useState<'composition' | 'volumes' | 'result'>('composition');
  const [revision, setRevision] = useState<'initial' | 'conflict' | 'refreshed'>('initial');
  const next = useRef(3);
  const compact = useMedia('(max-width: 899.98px)');
  const remembered = scenario === 'suggested';
  const visibleDirectory = revision === 'refreshed'
    ? directory.map(type => type.id === 'anchor' ? { ...type, unit: source.unit } : type)
    : directory;
  const typeOf = (id: string) => visibleDirectory.find(type => type.id === id);
  const candidates = group ? visibleDirectory.filter(type => type.group === group) : visibleDirectory;
  const readyComposition = rows.length > 0 && rows.every(row => row.type) && rows.some(row => row.primary);
  const ready = readyComposition && rows.every(row => !preview(row, typeOf(row.type)).error) && revision !== 'conflict';
  const active = rows.find(row => row.key === selected);

  function add(type?: WorkType) {
    const key = next.current++;
    if (type) onCreate(type);
    setRows(current => [...current, assignment(key, type?.id, current.length === 0)]);
    setSelected(key);
    setFocus(key);
    setDirty(true);
    if (variant === 'b' && compact) setSmallEdit(true);
  }

  function remove(key: number) {
    const index = rows.findIndex(row => row.key === key);
    const remaining = rows.filter(row => row.key !== key);
    const neighbor = remaining[Math.min(index, remaining.length - 1)];
    setRows(remaining.length === 1 ? [{ ...remaining[0], primary: true }] : remaining);
    setSelected(neighbor?.key ?? 0);
    setDirty(true);
    setSmallEdit(false);
    if (variant === 'b' || !neighbor) {
      requestAnimationFrame(() => document.getElementById(neighbor ? `assignment-item-${neighbor.key}` : 'add-assignment')?.focus());
    } else {
      setFocus(neighbor.key);
    }
  }

  function editor(row: Assignment): EditorProps {
    return {
      row, target: typeOf(row.type), candidates, used: rows.map(item => item.type),
      focus: focus === row.key, onFocus: () => setFocus(null),
      onChange: patch => { setRows(current => current.map(item => item.key === row.key ? { ...item, ...patch } : item)); setDirty(true); },
      onPrimary: () => { setRows(current => current.map(item => ({ ...item, primary: item.key === row.key }))); setDirty(true); },
      onRemove: () => remove(row.key),
    };
  }

  function submit() {
    if (!ready) return;
    if (scenario === 'conflict' && revision === 'initial') {
      setRevision('conflict');
    } else {
      onDone(remember ? 'Сопоставление и шаблон сохранены в макете.' : 'Сопоставление сохранено в макете.');
    }
  }

  const original = <SourceRow remembered={remembered}
    onClear={() => dirty ? setRemoving(true) : onDone('Подстановка снята. Шаблон сохранён.')} />;
  const heading = <div className="flex flex-wrap items-center justify-between gap-2">
    <h2 className="text-title-medium">Назначения</h2>
    <div className="flex flex-wrap gap-2">
      <Select variant="chip" emptyItem="Все группы" aria-label="Группа видов работ" value={group} onValueChange={setGroup}>
        <SelectItem value="Монтаж">Монтаж</SelectItem><SelectItem value="Контроль">Контроль</SelectItem>
      </Select>
      <Button id="add-assignment" variant="outlined" multiline icon={<Icon icon={Add} size={18} />}
        onClick={() => add()}>Добавить назначение</Button>
    </div>
  </div>;

  const result = <div className="space-y-3">
    {revision === 'conflict' && <Banner tone="error"
      actions={[{ label: 'Перечитать и проверить', onClick: () => setRevision('refreshed') }]}>
      Единицу работы изменили после проверки. Введённые значения сохранены.
    </Banner>}
    <section aria-label="Итог сопоставления" className="min-w-0 space-y-2 rounded-lg bg-surface-container-low p-3">
      <h2 className="text-title-medium">Итог сопоставления</h2>
      <p className="text-body-small text-on-surface-variant">Объёмы строки учитываются в плане, пока эта редакция действующая.</p>
      {rows.length === 0 && <p className="text-body-medium">Добавьте назначение.</p>}
      <ul className="divide-y divide-outline-variant">
        {rows.map(row => {
          const type = typeOf(row.type);
          const volume = preview(row, type);
          return <li key={row.key} className="flex flex-wrap items-baseline justify-between gap-x-3 gap-y-1 py-2">
            <span className="min-w-0 flex-1 basis-52 break-words text-body-medium">
              {type ? caption(type) : 'Вид не выбран'}{row.primary && <span className="text-primary"> · основной</span>}
            </span>
            <span className="text-body-medium tabular-nums">
              {revision === 'conflict' ? 'Требует проверки' : volume.error ?? `${volume.value} ${type?.unit}`}
            </span>
          </li>;
        })}
      </ul>
      {rows.length > 0 && !rows.some(row => row.primary) && <p className="text-body-small text-error">Назначьте основной вид.</p>}
    </section>
    <Checkbox label={rows.some(row => row.mode === 'explicit')
      ? 'Запомнить состав для шифра. Явные объёмы вводятся при следующем импорте.'
      : `Запомнить сопоставление для шифра «${source.code}»`}
      checked={remember} onChange={on => { setRemember(on); setDirty(true); }} />
  </div>;

  const closeEdit = () => {
    setSmallEdit(false);
    requestAnimationFrame(() => document.getElementById(`assignment-item-${selected}`)?.focus());
  };

  return <Modal open onOpenChange={on => { if (!on) onClose(); }} title="Строка 2: виды работ" wide isDirty={dirty}
    footer={<><ModalExit />{variant === 'c'
      ? <ModalPrimary disabled={!readyComposition} onClick={() => setStage('volumes')}>К объёмам</ModalPrimary>
      : <ModalPrimary disabled={!ready} onClick={submit}>Сопоставить</ModalPrimary>}</>}>
    <div className="space-y-4">
      {original}
      {heading}
      {variant === 'b' ? <div className="grid min-w-0 gap-4 min-[900px]:grid-cols-2">
        <ul className="min-w-0 space-y-1" aria-label="Состав назначений">
          {rows.map(row => {
            const type = typeOf(row.type);
            const volume = preview(row, type);
            return <li key={row.key}>
              <Button id={`assignment-item-${row.key}`} multiline
                className="w-full !justify-start text-left"
                variant={selected === row.key ? 'tonal' : 'text'} aria-pressed={selected === row.key}
                onClick={() => { setSelected(row.key); if (compact) setSmallEdit(true); }}>
                <span className="min-w-0 break-words">{type ? caption(type) : 'Выберите вид'}
                  <span className="block text-body-small">{row.primary ? 'Основной вид · ' : ''}{volume.error ? 'Требует ввода' : `${volume.value} ${type?.unit}`}</span>
                </span>
              </Button>
            </li>;
          })}
        </ul>
        {!compact && active && <AssignmentCard editor={editor(active)} modeInHeading />}
      </div> : <div className="space-y-2">
        {rows.map(row => <AssignmentCard key={row.key} editor={editor(row)} identityOnly={variant === 'c'} />)}
      </div>}
      <Button multiline onClick={() => setCreating(true)}>Создать вид в классификаторе</Button>
      {variant !== 'c' && result}
      {smallEdit && active && <WindowStep title="Назначение" isDirty={false} onBack={closeEdit}
        footer={<ModalExit>К списку</ModalExit>}>
        <div className="space-y-4">{original}<AssignmentCard editor={editor(active)} modeInHeading /></div>
      </WindowStep>}
      {stage !== 'composition' && <WindowStep title="Объёмы работ" isDirty={false} onBack={() => setStage('composition')}
        footer={<><ModalExit>К составу</ModalExit><ModalPrimary onClick={() => setStage('result')}>К проверке</ModalPrimary></>}>
        <div className="space-y-4">
          {original}
          {rows.map(row => <section key={row.key} className="min-w-0 space-y-2 rounded-lg border border-outline-variant p-3">
            <h3 className="break-words text-title-medium">{typeOf(row.type)?.name}</h3>
            <QuantityFields {...editor(row)} />
          </section>)}
        </div>
        {stage === 'result' && <WindowStep title="Проверка сопоставления" isDirty={false} onBack={() => setStage('volumes')}
          footer={<><ModalExit>К объёмам</ModalExit><ModalPrimary disabled={!ready} onClick={submit}>Сопоставить</ModalPrimary></>}>
          <div className="space-y-4">{original}{result}</div>
        </WindowStep>}
      </WindowStep>}
      {creating && <CreateType onBack={() => setCreating(false)} onSave={type => { setCreating(false); add(type); }} />}
      <ConfirmDialog open={removing} onOpenChange={setRemoving} title="Отменить подстановку?"
        description="Сопоставление будет снято, черновик сброшен. Шаблон сохранится."
        confirmLabel="Отменить подстановку" cancelLabel="Продолжить редактирование"
        onConfirm={() => onDone('Подстановка снята. Шаблон сохранён.')} />
    </div>
  </Modal>;
}

function CreateType({ onBack, onSave }: { onBack: () => void; onSave: (type: WorkType) => void }) {
  const [name, setName] = useState('');
  const [unit, setUnit] = useState('шт');
  return <WindowStep title="Создать вид в классификаторе" isDirty={!!name.trim()} onBack={onBack} footer={<>
    <ModalExit />
    <ModalPrimary disabled={!name.trim()} onClick={() => onSave({
      id: `custom-${newLocalId()}`, name: name.trim(), code: '', unit, group: '',
    })}>Завести и выбрать</ModalPrimary>
  </>}>
    <div className="space-y-3">
      <p className="text-body-medium text-on-surface-variant">Действие сразу создаёт запись классификатора.</p>
      <TextField label="Название вида работы" value={name} onChange={event => setName(event.target.value)} />
      <Select label="Единица вида работы" value={unit} onValueChange={setUnit}>
        <SelectItem value="шт">шт</SelectItem><SelectItem value="м">м</SelectItem>
      </Select>
    </div>
  </WindowStep>;
}
