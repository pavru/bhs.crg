import { useState } from 'react';
import { useNavigate } from 'react-router';
import { useCan } from '@/shared/api/access';
import { classificationTreeUrl } from '@/shared/api/classificationTrees';
import { SYSTEM_CLASSIFICATION_TREES, useChangeClassificationTreeValue } from '@/shared/api/enumTypes';
import type { EnumOptionDef, EnumTypeDef } from '@/shared/api/types';
import { Button, IconButton } from '@/shared/ui/Button';
import { Delete, Edit, FolderOpen } from '@/shared/ui/icons';
import { DetailHeader, DetailTitle } from '@/shared/ui/ListDetailShell';
import { ListItem } from '@/shared/ui/ListItem';
import { Modal, ModalExit, ModalPrimary } from '@/shared/ui/Modal';
import { TextField } from '@/shared/ui/TextField';
import { apiError, isConflict } from '@/shared/utils/apiError';

type Edit = { method: 'post' | 'put' | 'delete'; option: EnumOptionDef; version: string };

export function ClassificationTreeEnumDetail({ type }: { type: EnumTypeDef }) {
  const can = useCan();
  const navigate = useNavigate();
  const [edit, setEdit] = useState<Edit>();
  const change = useChangeClassificationTreeValue();
  const canChange = can.permission('core.types.edit') && !!type.version;
  const canOpen = can.permission('core.catalog.read');
  const isNew = edit?.method === 'post';
  const removing = edit?.method === 'delete';
  const stale = edit?.version !== type.version && isConflict(change.error);

  function open(method: Edit['method'], option: EnumOptionDef) {
    if (!type.version) return;
    change.reset();
    setEdit({ method, version: type.version, option: { ...option } });
  }

  return <div className="flex min-h-0 flex-1 flex-col">
    <DetailHeader dirty={false} saving={false} onSaveAll={async () => {}} heading={<><DetailTitle>{type.name}</DetailTitle>
      <p className="text-body-small text-on-surface-variant">Системное перечисление · {type.code}</p></>}
      actions={canChange && <Button variant="tonal" onClick={() => open('post', { code: '', label: '' })}>
        Добавить значение
      </Button>} />
    <div className="flex-1 overflow-y-auto p-4">
      {type.values.map(option => {
        const system = SYSTEM_CLASSIFICATION_TREES.some(code => code === option.code);
        return <ListItem key={option.code} passive headline={option.label}
          supporting={system ? `${option.code} · Системное значение` : option.code}
          action={!system && (canChange || canOpen) ? <span className="flex gap-1">
            {canOpen && <IconButton icon={FolderOpen} label={`Открыть дерево «${option.label}»`}
              onClick={() => void navigate(classificationTreeUrl(option.code))} />}
            {canChange && <>
              <IconButton icon={Edit} label={`Переименовать «${option.label}»`} onClick={() => open('put', option)} />
              <IconButton icon={Delete} label={`Удалить «${option.label}»`} danger onClick={() => open('delete', option)} />
            </>}
          </span> : undefined} />;
      })}
    </div>
    {edit && <Modal open busy={change.isPending}
      title={removing ? 'Удалить значение дерева' : isNew ? 'Добавить значение дерева' : 'Переименовать дерево'}
      onOpenChange={open => { if (!open) setEdit(undefined); }}
      footer={<><ModalExit /><ModalPrimary
        disabled={stale || (!removing && (!edit.option.code.trim() || !edit.option.label.trim()))}
        onClick={() => change.mutate({ method: edit.method, version: edit.version, ...edit.option },
          { onSuccess: () => setEdit(undefined) })}>{removing ? 'Удалить' : 'Сохранить'}</ModalPrimary></>}>
      <div className="space-y-4">
        {removing ? <p>Удалить дерево «{edit.option.label}»? Удаление доступно для дерева без групп.</p> : <>
          <TextField label="Код дерева" value={edit.option.code} readOnly={!isNew}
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
  </div>;
}
