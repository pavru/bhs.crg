import { useState } from 'react';
import { useNavigate } from 'react-router';
import { useCan } from '@/shared/api/access';
import { classificationTreeUrl } from '@/shared/api/classificationTrees';
import { CLASSIFICATION_TREE_ENUM, useChangeManagedEnumValue } from '@/shared/api/enumTypes';
import type { EnumOptionDef, EnumTypeDef } from '@/shared/api/types';
import { IconButton } from '@/shared/ui/Button';
import { Delete, Edit, FolderOpen } from '@/shared/ui/icons';
import { ValuesEditor } from './EnumTypesSection';
import { Modal, ModalExit, ModalPrimary } from '@/shared/ui/Modal';
import { TextField } from '@/shared/ui/TextField';
import { apiError, isConflict } from '@/shared/utils/apiError';

type Edit = { method: 'post' | 'put' | 'delete'; option: EnumOptionDef; version: string };

export function ManagedEnumValues({ type }: { type: EnumTypeDef }) {
  const can = useCan();
  const navigate = useNavigate();
  const [edit, setEdit] = useState<Edit>();
  const isTree = type.code === CLASSIFICATION_TREE_ENUM;
  const change = useChangeManagedEnumValue(type.id, isTree);
  const canChange = can.permission('core.types.edit') && !!type.version && type.supportsValueExtensions === true;
  const canOpen = isTree && can.permission('core.catalog.read');
  const protectedCodes = new Set(type.protectedValueCodes);
  const usedCodes = new Set(type.usedValueCodes);
  const isNew = edit?.method === 'post';
  const removing = edit?.method === 'delete';
  const stale = edit?.version !== type.version && isConflict(change.error);

  function open(method: Edit['method'], option: EnumOptionDef) {
    if (!canChange || !type.version) return;
    change.reset();
    setEdit({ method, version: type.version, option: { ...option } });
  }

  return <>
    <ValuesEditor values={type.values} protectedCodes={protectedCodes}
      onAdd={canChange ? () => open('post', { code: '', label: '' }) : undefined}
      actions={option => !protectedCodes.has(option.code) && (canChange || canOpen) ? <span className="flex gap-1">
        {canOpen && <IconButton icon={FolderOpen} label={`Открыть дерево «${option.label}»`}
          onClick={() => void navigate(classificationTreeUrl(option.code))} />}
        {canChange && <>
          <IconButton icon={Edit} label={`Переименовать «${option.label}»`} onClick={() => open('put', option)} />
          {!usedCodes.has(option.code) && <IconButton icon={Delete} label={`Удалить «${option.label}»`}
            danger onClick={() => open('delete', option)} />}
        </>}
      </span> : null}
    />
    {edit && canChange && <Modal open busy={change.isPending}
      title={removing ? 'Удалить значение' : isNew ? 'Добавить значение' : 'Изменить подпись'}
      onOpenChange={open => { if (!open) setEdit(undefined); }}
      footer={<><ModalExit /><ModalPrimary
        disabled={stale || (!removing && (!edit.option.code.trim() || !edit.option.label.trim()))}
        onClick={() => change.mutate({ method: edit.method, version: edit.version, ...edit.option },
          { onSuccess: () => setEdit(undefined) })}>{removing ? 'Удалить' : 'Сохранить'}</ModalPrimary></>}>
      <div className="space-y-4">
        {removing ? <p>Удалить значение «{edit.option.label}»?</p> : <>
          <TextField label="Код значения" value={edit.option.code} readOnly={!isNew}
            hint={isNew ? 'После сохранения код закрепляется.' : undefined}
            onChange={event => setEdit({ ...edit, option: { ...edit.option, code: event.currentTarget.value } })} />
          <TextField label="Название" value={edit.option.label}
            onChange={event => setEdit({ ...edit, option: { ...edit.option, label: event.currentTarget.value } })} />
        </>}
        {change.isError && <p role="alert" className="text-body-medium text-error">
          {stale ? 'Перечисление изменилось. Откройте значение заново.' : apiError(change.error, 'Изменение не сохранено')}
        </p>}
      </div>
    </Modal>}
  </>;
}
