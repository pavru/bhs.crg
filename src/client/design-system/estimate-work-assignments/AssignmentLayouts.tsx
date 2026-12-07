import { formatQuantity } from '@/shared/format/format';
import { Button } from '@/shared/ui/Button';
import { DataGrid, type DataGridColumn } from '@/shared/ui/DataGrid';
import { Icon } from '@/shared/ui/Icon';
import { Add, ArrowBack, ArrowForward } from '@/shared/ui/icons';
import { ListItem } from '@/shared/ui/ListItem';
import { StatusText } from '@/shared/ui/StatusText';
import { useState } from 'react';
import { ModeField, RemoveAction, RoleAction, VolumeField, VolumePreview, type EditorProps } from './AssignmentFields';
import { volume, type Assignment } from './model';

const surface = 'min-w-0 rounded-lg border border-outline-variant bg-surface';

function rowCaption(row: Assignment, editor: EditorProps) {
  const amount = volume(row);
  const detail = editor.scenario === 'batch' && row.mode === 'explicit' ? 'Нужен ввод по строкам'
    : amount === null ? 'Объём не задан' : `${formatQuantity(amount)} ${row.unit}`;
  return `${editor.primary === row.id ? 'Основной вид' : 'Дополнительный вид'} · ${detail}`;
}

export function ListAndDetail({ editor, activeId, onSelect }: {
  editor: EditorProps; activeId: string; onSelect: (id: string) => void;
}) {
  const active = editor.assignments.find(row => row.id === activeId) ?? editor.assignments[0];
  return (
    <div className="grid items-start gap-4 md:grid-cols-[minmax(0,2fr)_minmax(0,3fr)]">
      <section aria-label="Назначения" className={surface}>
        <div className="flex flex-wrap items-center justify-between gap-2 border-b border-outline-variant p-4">
          <h2 className="text-title-medium">Назначения</h2>
          <Button variant="text" icon={<Icon icon={Add} />} onClick={editor.onAdd}>Добавить вид</Button>
        </div>
        {editor.assignments.map(row => (
          <ListItem key={row.id} headline={row.name} supporting={rowCaption(row, editor)}
            selected={row.id === active?.id} onClick={() => onSelect(row.id)} />
        ))}
        {!active && <p className="p-4 text-body-medium text-on-surface-variant">Добавьте вид работы.</p>}
      </section>
      {active && <section aria-label="Карточка назначения" className={`${surface} space-y-4 p-4 md:p-5`}>
        <div className="flex items-start justify-between gap-2">
          <div className="space-y-1">
            <h2 className="text-title-large">{active.name}</h2>
            <p className="text-body-small text-on-surface-variant">{active.branch || 'Без группы'}</p>
          </div>
          <RemoveAction row={active} editor={editor} />
        </div>
        <RoleAction row={active} editor={editor} />
        <div className="grid items-start gap-3 sm:grid-cols-2">
          <ModeField row={active} editor={editor} />
          <VolumeField row={active} editor={editor} />
        </div>
        <div className="space-y-1 rounded-md bg-surface-container-low p-3">
          <p className="text-label-medium text-on-surface-variant">Плановый объём</p>
          <VolumePreview row={active} scenario={editor.scenario} />
        </div>
      </section>}
    </div>
  );
}

export function AssignmentTable({ editor }: { editor: EditorProps }) {
  const columns: DataGridColumn<Assignment>[] = [
    { key: 'name', label: 'Вид работы', rowHeader: true, wrap: true, cell: row => <div className="space-y-1">
      <p>{row.name}</p><p className="text-body-small text-on-surface-variant">{row.branch || 'Без группы'}</p>
    </div> },
    { key: 'role', label: 'Роль', width: 'w-40', cell: row => <RoleAction row={row} editor={editor} /> },
    { key: 'mode', label: 'Способ задания', width: 'w-56', cell: row => <ModeField row={row} editor={editor} /> },
    { key: 'volume', label: 'Значение', width: 'w-40', wrap: true, cell: row => <VolumeField row={row} editor={editor} /> },
    { key: 'preview', label: 'Плановый объём', width: 'w-40', wrap: true,
      cell: row => <VolumePreview row={row} scenario={editor.scenario} /> },
    { key: 'remove', label: 'Действие', cell: row => <RemoveAction row={row} editor={editor} /> },
  ];
  return (
    <section aria-label="Назначения" className={surface}>
      <div className="flex flex-wrap items-center justify-between gap-2 px-4 py-3">
        <h2 className="text-title-medium">Назначения</h2>
        <Button variant="outlined" icon={<Icon icon={Add} />} onClick={editor.onAdd}>Добавить вид</Button>
      </div>
      <div className="hidden md:block">
        <DataGrid rows={editor.assignments} columns={columns} rowKey={row => row.id} framed={false} />
      </div>
      <div className="divide-y divide-outline-variant md:hidden">
        {editor.assignments.map(row => <div key={row.id} className="space-y-3 p-4">
          <div className="flex items-center justify-between gap-2">
            <h3 className="text-title-medium">{row.name}</h3>
            <RemoveAction row={row} editor={editor} />
          </div>
          <RoleAction row={row} editor={editor} />
          <ModeField row={row} editor={editor} />
          <VolumeField row={row} editor={editor} />
          <VolumePreview row={row} scenario={editor.scenario} />
        </div>)}
      </div>
    </section>
  );
}

const steps = ['Состав работ', 'Объёмы', 'Проверка'] as const;

export function AssignmentWizard({ editor, result }: { editor: EditorProps; result: React.ReactNode }) {
  const [step, setStep] = useState(0);
  return (
    <section aria-label="Шаги разноски" className={`${surface} mx-auto max-w-3xl space-y-4 p-4 md:p-5`}>
      <ol aria-label="Шаги" className="flex flex-wrap items-center gap-x-4 gap-y-1 border-b border-outline-variant pb-3">
        {steps.map((label, index) => <li key={label} aria-current={index === step ? 'step' : undefined}>
          <StatusText tone={index === step ? 'primary' : 'neutral'}>{index + 1}. {label}</StatusText>
        </li>)}
      </ol>
      <h2 className="text-title-large">{steps[step]}</h2>
      {step === 0 && <>
        <ul className="divide-y divide-outline-variant">
          {editor.assignments.map(row => <li key={row.id} className="flex flex-wrap items-center justify-between gap-2 py-2">
            <span className="text-body-large">{row.name} · {row.unit}</span>
            <div className="flex items-center gap-1"><RoleAction row={row} editor={editor} />
              <RemoveAction row={row} editor={editor} /></div>
          </li>)}
        </ul>
        <Button variant="outlined" icon={<Icon icon={Add} />} onClick={editor.onAdd}>Добавить вид</Button>
      </>}
      {step === 1 && editor.assignments.map(row => <section key={row.id} className="space-y-2 border-b border-outline-variant pb-3">
        <h3 className="text-title-medium">{row.name}{editor.primary === row.id ? ' · основной' : ''}</h3>
        <div className="grid items-start gap-3 sm:grid-cols-[minmax(0,2fr)_minmax(0,2fr)_minmax(0,1.5fr)]">
          <ModeField row={row} editor={editor} />
          <VolumeField row={row} editor={editor} />
          <VolumePreview row={row} scenario={editor.scenario} />
        </div>
      </section>)}
      {step === 2 && result}
      <div className="flex flex-wrap justify-between gap-2">
        {step > 0 && <Button variant="text" icon={<Icon icon={ArrowBack} />} onClick={() => setStep(step - 1)}>Назад</Button>}
        {step < 2 && <Button variant="filled" className="ml-auto" trailingIcon={<Icon icon={ArrowForward} />} disabled={!editor.primary}
          onClick={() => setStep(step + 1)}>Далее</Button>}
      </div>
    </section>
  );
}
