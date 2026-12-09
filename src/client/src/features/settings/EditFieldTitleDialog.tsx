import { useState } from 'react';
import { Modal, ModalExit, ModalPrimary } from '@/shared/ui/Modal';
import { TextField } from '@/shared/ui/TextField';
import type { SchemaField } from '@/shared/api/schema';

export function EditFieldTitleDialog({ field, onConfirm, onClose }: {
  field: SchemaField;
  onConfirm: (title: string) => void;
  onClose: () => void;
}) {
  const [title, setTitle] = useState(field.title);
  const formId = 'type-field-title';
  return <Modal open onOpenChange={open => { if (!open) onClose(); }}
    title={`Подпись поля «${field.key}»`}
    footer={<><ModalExit /><ModalPrimary type="submit" form={formId} disabled={!title.trim()}>Применить</ModalPrimary></>}>
    <form id={formId} onSubmit={event => {
      event.preventDefault();
      if (!title.trim()) return;
      if (title.trim() !== field.title) onConfirm(title.trim());
      onClose();
    }}>
      <TextField autoFocus required label="Отображаемая подпись" value={title}
        onChange={event => setTitle(event.target.value)} />
    </form>
  </Modal>;
}
