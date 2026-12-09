import { useState } from 'react';
import { Button } from '@/shared/ui/Button';
import { MoveButtons } from '@/shared/ui/MoveButtons';
import { TextField } from '@/shared/ui/TextField';
import type { SchemaField } from '@/shared/api/schema';

export function ProtectedFieldDetails({ field, onAppendOption, onMoveUp, onMoveDown, isFirst = false, isLast = false }: {
  field: SchemaField;
  onAppendOption?: (option: string) => void;
  onMoveUp?: () => void;
  onMoveDown?: () => void;
  isFirst?: boolean;
  isLast?: boolean;
}) {
  const [value, setValue] = useState('');
  const trimmed = value.trim();
  return <div className="px-3 py-2 border-t border-outline-variant space-y-2 text-body-small">
    {field.defaultValue !== undefined && <p>По умолчанию: {JSON.stringify(field.defaultValue)}</p>}
    {field.expression && <p className="font-mono break-all">{field.expression}</p>}
    {!!field.tags?.length && <p>Тэги: {field.tags.join(', ')}</p>}
    {!!field.options?.length && <p>Варианты: {field.options.join(', ')}</p>}
    {onAppendOption && <div className="flex items-center gap-2">
      <TextField density="dense" label="Новый вариант" value={value} onChange={event => setValue(event.target.value)} />
      <Button variant="outlined" disabled={!trimmed || field.options?.includes(trimmed)}
        onClick={() => { onAppendOption(trimmed); setValue(''); }}>Добавить вариант</Button>
    </div>}
    {(onMoveUp || onMoveDown) && <MoveButtons onUp={() => onMoveUp?.()} onDown={() => onMoveDown?.()}
      isFirst={isFirst} isLast={isLast} />}
  </div>;
}
