import { formatQuantity } from '@/shared/format/format';
import { Button, IconButton } from '@/shared/ui/Button';
import { Delete, Star } from '@/shared/ui/icons';
import { Modal, ModalExit, ModalPrimary } from '@/shared/ui/Modal';
import { NumberInput } from '@/shared/ui/NumberInput';
import { Select, SelectItem } from '@/shared/ui/Select';
import { StatusText } from '@/shared/ui/StatusText';
import { useState } from 'react';
import { source, volume, workTypes, type Assignment, type Scenario, type VolumeMode, type WorkType } from './model';

export interface EditorProps {
  assignments: Assignment[];
  primary: string | null;
  scenario: Scenario;
  onPrimary: (id: string) => void;
  onChange: (id: string, patch: Partial<Assignment>) => void;
  onRemove: (id: string) => void;
  onAdd: () => void;
}

export function RoleAction({ row, editor }: { row: Assignment; editor: EditorProps }) {
  return editor.primary === row.id ? (
    <StatusText tone="primary" icon={Star}>Основной вид</StatusText>
  ) : (
    <Button variant="text" onClick={() => editor.onPrimary(row.id)}
      aria-label={`Сделать основным — ${row.name}`}>Сделать основным</Button>
  );
}

export function RemoveAction({ row, editor }: { row: Assignment; editor: EditorProps }) {
  return <IconButton icon={Delete} label={`Снять назначение — ${row.name}`}
    onClick={() => editor.onRemove(row.id)} />;
}

export function ModeField({ row, editor }: { row: Assignment; editor: EditorProps }) {
  return (
    <Select label="Способ задания объёма" value={row.mode}
      onValueChange={mode => editor.onChange(row.id, { mode: mode as VolumeMode })}>
      <SelectItem value="explicit">Явный ввод</SelectItem>
      <SelectItem value="factor">По коэффициенту</SelectItem>
    </Select>
  );
}

export function VolumeField({ row, editor }: { row: Assignment; editor: EditorProps }) {
  const isFactor = row.mode === 'factor';
  return (
    <div className="space-y-1">
      {editor.scenario === 'batch' && !isFactor ? (
        <p className="text-body-medium text-on-surface-variant">Вводится по каждой строке, {row.unit}</p>
      ) : (
        <NumberInput label={isFactor ? 'Коэффициент' : 'Объём работы'} unit={isFactor ? null : row.unit}
          value={isFactor ? row.factor : row.explicit}
          onChange={value => editor.onChange(row.id, isFactor ? { factor: value } : { explicit: value })} />
      )}
      {!isFactor && editor.scenario !== 'batch' && volume(row) === null && (
        <StatusText tone="warning">Укажите объём</StatusText>
      )}
      {isFactor && volume(row) === null && (
        <StatusText tone="warning">Укажите положительный коэффициент</StatusText>
      )}
    </div>
  );
}

export function VolumePreview({ row, scenario }: { row: Assignment; scenario: Scenario }) {
  const amount = volume(row);
  if (scenario === 'batch' && row.mode === 'explicit') {
    return <StatusText tone="warning">Нужен ввод по строкам</StatusText>;
  }
  if (amount === null) return <span className="text-body-small text-on-surface-variant">Объём не задан</span>;
  return (
    <div className="space-y-0.5">
      <p className="text-title-medium tabular-nums">{formatQuantity(amount)} {row.unit}</p>
      {row.mode === 'factor' && (
        <p className="text-body-small text-on-surface-variant">
          {scenario === 'batch' && 'Для строки № 12: '}{formatQuantity(source.volume)} {source.unit} × {row.factor}
        </p>
      )}
    </div>
  );
}

export function WorkTypePicker({ used, onPick, onClose }: {
  used: Assignment[];
  onPick: (item: WorkType) => void;
  onClose: () => void;
}) {
  const [branch, setBranch] = useState('');
  const [workType, setWorkType] = useState('');
  const branches = ['Металлоконструкции', ...new Set(workTypes.map(item => item.branch).filter(Boolean))];
  const inBranch = workTypes.filter(item => !branch || (branch === 'ungrouped' ? !item.branch
    : item.branch === branch || item.branch.startsWith(`${branch} /`)));
  const chosen = inBranch.find(item => item.id === workType && !used.some(row => row.id === item.id));
  return (
    <Modal open nothingToLose title="Добавить вид работы" onOpenChange={open => { if (!open) onClose(); }}
      footer={<><ModalExit /><ModalPrimary onClick={() => { if (chosen) onPick(chosen); }}
        disabled={!chosen}>Добавить</ModalPrimary></>}>
      <div className="space-y-4">
        <Select label="Ветка классификатора" value={branch} emptyItem="Все группы"
          onValueChange={value => { setBranch(value); setWorkType(''); }}>
          {branches.map(item => <SelectItem key={item} value={item}>{item}</SelectItem>)}
          <SelectItem value="ungrouped">Без группы</SelectItem>
        </Select>
        <Select label="Вид работы" value={workType} placeholder="Выберите вид" onValueChange={setWorkType}>
          {inBranch.map(item => <SelectItem key={item.id} value={item.id}
            disabled={used.some(row => row.id === item.id)}>{item.name} · {item.unit}</SelectItem>)}
        </Select>
      </div>
    </Modal>
  );
}
