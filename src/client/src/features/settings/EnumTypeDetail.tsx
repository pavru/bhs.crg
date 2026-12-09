import { useState } from 'react';
import { useCan } from '@/shared/api/access';
import type { EnumOptionDef, EnumTypeDef } from '@/shared/api/types';
import { useUpdateEnumType, useDeleteEnumType, useSetEnumTypeGroup, buildEnumTypeDto } from '@/shared/api/enumTypes';
import { Card } from '@/shared/ui/Card';
import { TextField } from '@/shared/ui/TextField';
import { ConfirmDialog } from '@/shared/ui/ConfirmDialog';
import { withRowUids } from '@/shared/utils/rowIdentity';
import { FieldTypeDetailHeader } from './FieldTypeDetailHeader';
import { FieldTypeUsage } from './FieldTypeUsageWarning';
import { ManagedEnumValues } from './ManagedEnumValues';
import { ValuesEditor } from './EnumTypesSection';
import { useRegisterEditor } from './typeEditorRegistry';

export function EnumTypeDetail({ type, allGroups, usedByNames, dirty, saving, onSaveAll, onRevert, onDuplicate, onDeleted }: {
  type: EnumTypeDef; allGroups: string[]; usedByNames: string[];
  dirty: boolean; saving: boolean; onSaveAll: () => Promise<void>; onRevert: () => void; onDuplicate: () => void; onDeleted: () => void;
}) {
  const canEdit = useCan().permission('core.types.edit');
  const editable = canEdit && type.definitionEditable !== false && !type.isSystemManaged;
  const [name, setName] = useState(type.name);
  const [description, setDescription] = useState(type.description ?? '');
  // Личности строк заводим здесь, у владельца состояния (issue #517) — иначе перестановка
  // двигает не тот вариант.
  const [values, setValues] = useState<EnumOptionDef[]>(() => withRowUids(type.values ?? []));
  const [error, setError] = useState('');
  const [confirmDelete, setConfirmDelete] = useState(false);

  const update = useUpdateEnumType(type.id);
  const del = useDeleteEnumType();
  const groupMutation = useSetEnumTypeGroup();

  const localDirty = editable && (name !== type.name
    || description !== (type.description ?? '')
    || JSON.stringify(values) !== JSON.stringify(type.values ?? []));

  async function save() {
    if (!localDirty) return;
    if (!name.trim()) { setError('Укажите название'); throw new Error('validation'); }
    const cleaned = values.map(v => ({ code: v.code.trim(), label: v.label.trim() })).filter(v => v.code && v.label);
    if (cleaned.length === 0) { setError('Добавьте хотя бы один вариант'); throw new Error('validation'); }
    const codes = new Set<string>();
    for (const v of cleaned) {
      if (codes.has(v.code)) { setError(`Код «${v.code}» повторяется`); throw new Error('validation'); }
      codes.add(v.code);
    }
    setError('');
    try {
      await update.mutateAsync(buildEnumTypeDto(name.trim(), type.code, description.trim() || undefined, cleaned));
    } catch (e: unknown) {
      setError(e instanceof Error ? e.message : 'Ошибка сохранения'); throw e;
    }
  }
  const reset = () => { setName(type.name); setDescription(type.description ?? ''); setValues(withRowUids(type.values ?? [])); setError(''); };
  useRegisterEditor('enum', localDirty, save, reset);

  return (
    <div className="flex flex-col min-h-0 flex-1">
      <FieldTypeDetailHeader module={type.module} managed={type.isSystemManaged} name={name} code={type.code} chip="Перечисление" usedBy={usedByNames.length}
        dirty={dirty} saving={saving} onSaveAll={editable ? onSaveAll : undefined} onRevert={editable ? onRevert : undefined} onDuplicate={canEdit ? onDuplicate : undefined}
        allGroups={allGroups} group={type.group} onGroup={editable ? group => groupMutation.mutate({ id: type.id, group }) : undefined}
        onDelete={editable ? () => setConfirmDelete(true) : undefined} />
      <div className="flex-1 min-h-0 overflow-y-auto px-6 py-5">
        <div className="mx-auto max-w-3xl space-y-4">
          <Card title="Параметры">
            <div className="grid grid-cols-2 gap-3">
              <TextField label="Название" readOnly={!editable} value={name} onChange={e => setName(e.target.value)} required />
              <TextField label="Код" value={type.code} onChange={() => {}} disabled className="font-mono" />
            </div>
            <TextField label="Описание" readOnly={!editable} value={description} onChange={e => setDescription(e.target.value)} />
          </Card>

          <Card title={`Варианты · ${type.isSystemManaged ? type.values.length : values.length}`}>
            {type.isSystemManaged ? <ManagedEnumValues type={type} />
              : <ValuesEditor values={values} onChange={editable ? setValues : undefined} />}
          </Card>

          {error && <p className="text-body-medium text-error">{error}</p>}
        </div>
      </div>
      <ConfirmDialog open={editable && confirmDelete} onOpenChange={setConfirmDelete}
        title={`Удалить тип «${type.name}»?`}
        description={<p>Поля документов, использующие это перечисление, перестанут резолвить варианты. Действие необратимо.</p>}
        confirmLabel={`Удалить «${type.name}»`}
        blocked={usedByNames.length ? <FieldTypeUsage usedByNames={usedByNames} /> : undefined}
        onConfirm={() => del.mutateAsync(type.id).then(onDeleted)} />
    </div>
  );
}
