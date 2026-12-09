import { useContext, useState, type ReactNode } from 'react';
import { createPortal } from 'react-dom';
import { Banner } from '@/shared/ui/Banner';
import { Button } from '@/shared/ui/Button';
import { Card } from '@/shared/ui/Card';
import { Icon } from '@/shared/ui/Icon';
import { LockIcon } from '@/shared/ui/icons';
import { Modal, ModalExit, ModalPrimary } from '@/shared/ui/Modal';
import { Select, SelectItem } from '@/shared/ui/Select';
import type { SchemaField } from '@/shared/api/schema';
import type { DocumentType } from '@/shared/api/types';
import { inlineProtection, NoticeSlot, protectionVariant } from './preview';

export function NoticeSlotProvider({ children }: { children: ReactNode }) {
  const [element, attach] = useState<HTMLSpanElement | null>(null);
  return <NoticeSlot.Provider value={{ element, attach }}>{children}</NoticeSlot.Provider>;
}

export function ProtectionNotice({ slot, level, captions = false }: {
  slot: 'banner' | 'card'; level?: DocumentType['editLevel']; captions?: boolean;
}) {
  const captionSlot = useContext(NoticeSlot);
  if (inlineProtection || slot !== (protectionVariant === 'b' ? 'banner' : 'card')) return null;
  const explanation = level === 'Open'
    ? 'Параметры определения защищены. Схему можно редактировать при наличии права.'
    : level === 'Extendable'
      ? 'Системное определение защищено. Разрешены расширения.'
      : 'Система задаёт состав определения.';
  const caption = captions && <span ref={captionSlot?.attach} />;
  if (slot === 'banner')
    return <Banner tone="info" icon={LockIcon}>
      <span className="font-medium">Управляется системой.</span>{' '}{explanation} {caption}
    </Banner>;
  return <Card variant="filled" className="mb-4 space-y-2">
    <details>
      <summary className="cursor-pointer rounded-xs py-1 text-title-small focus-ring">
        <span className="inline-flex items-center gap-2"><Icon icon={LockIcon} size={18} /> Защита определения</span>
      </summary>
      <p className="mt-2 text-body-medium text-on-surface-variant">{explanation}</p>
      {caption}
    </details>
  </Card>;
}

export function SchemaProtection({ fields, onPick }: {
  fields: SchemaField[]; onPick: (field: SchemaField) => void;
}) {
  const container = useContext(NoticeSlot)?.element;
  const [selecting, setSelecting] = useState(false);
  const [key, setKey] = useState('');
  if (!container || !fields.length) return null;
  const selected = fields.find(field => field.key === key);
  return <>
    {createPortal(<Button variant="text" onClick={() => { setKey(''); setSelecting(true); }}>
      Изменить подписи полей
    </Button>, container)}
    {selecting && <Modal open onOpenChange={setSelecting} title="Выберите поле"
      footer={<><ModalExit /><ModalPrimary disabled={!selected} onClick={() => {
        if (selected) { setSelecting(false); onPick(selected); }
      }}>Продолжить</ModalPrimary></>}>
      <Select label="Поле" value={key || undefined} onValueChange={setKey}>
        {fields.map(field => <SelectItem key={field.key} value={field.key}>{field.title || field.key}</SelectItem>)}
      </Select>
    </Modal>}
  </>;
}
