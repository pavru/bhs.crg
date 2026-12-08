import { useState } from 'react';
import { Button } from '@/shared/ui/Button';
import { Card } from '@/shared/ui/Card';
import { Icon } from '@/shared/ui/Icon';
import { Apartment, Check, ContentCopy, Edit } from '@/shared/ui/icons';
import { StatusText } from '@/shared/ui/StatusText';
import { Tooltip } from '@/shared/ui/Tooltip';
import { SCOPE_LABELS, type CatalogScope, type CommonDataEntry, type DocumentType } from '@/shared/api/types';

/** Detail профиля уровня (issue #258): бейдж «уровень», объяснитель «данные во всех документах»,
 *  ключ доступа в шаблоне со «Скопировать», превью полей + «Редактировать» (открывает форму записи). */
export function ProfileDetail({ scope, type, object, templateKey, onEdit }: {
  scope: CatalogScope; type: DocumentType; object?: CommonDataEntry; templateKey: string; onEdit: () => void;
}) {
  const [copied, setCopied] = useState(false);
  const key = `уровень.${templateKey}`;
  const copy = () => {
    navigator.clipboard?.writeText(key);
    setCopied(true); setTimeout(() => setCopied(false), 1500);
  };
  const preview = object ? Object.entries(object.data)
    .filter(([k, v]) => !k.startsWith('_') && v != null && v !== '' && typeof v !== 'object')
    .slice(0, 12) : [];
  return (
    <div className="max-w-2xl">
      <div className="flex items-start gap-3 mb-4">
        <span className="shrink-0 w-10 h-10 rounded-md bg-primary-container text-on-primary-container flex items-center justify-center">
          <Icon icon={Apartment} size={18} />
        </span>
        <div className="flex-1 min-w-0">
          <div className="flex items-center gap-2">
            <h2 className="text-title-medium text-on-surface">Данные: {SCOPE_LABELS[scope]}</h2>
            <StatusText tone="primary">уровень</StatusText>
          </div>
          <p className="text-body-small text-on-surface-variant mt-0.5">Тип: {type.name} · единственная запись уровня.</p>
        </div>
        <Button variant="outlined" icon={<Icon icon={Edit} size={18} />} onClick={onEdit} disabled={!object}>
          Редактировать
        </Button>
      </div>

      <Card className="mb-3">
        <p className="text-body-small text-on-surface-variant">
          Эти данные доступны <span className="font-medium">во всех документах уровня</span> — в шаблоне через ключ:
        </p>
        <div className="flex items-center gap-2 mt-1.5">
          <code className="text-body-small font-mono bg-surface-container text-on-surface px-2 py-1 rounded-xs">data.{key}.*</code>
          <Tooltip content="Скопировать ключ" name>
            <button type="button" onClick={copy}
              className="text-on-surface-variant hover:text-primary transition-colors">
              {copied ? <Icon icon={Check} size={18} className="text-success" /> : <Icon icon={ContentCopy} size={18} />}
            </button>
          </Tooltip>
        </div>
      </Card>

      {preview.length > 0 ? (
        <div className="rounded-md border border-outline-variant divide-y divide-surface-container">
          {preview.map(([k, v]) => (
            <div key={k} className="flex items-center gap-3 px-3 py-2 text-body-medium">
              <span className="text-on-surface-variant min-w-40 shrink-0">{k}</span>
              <span className="text-on-surface truncate">{String(v)}</span>
            </div>
          ))}
        </div>
      ) : (
        <p className="text-body-medium text-on-surface-variant px-1 py-4">
          Профиль пуст. Нажмите «Редактировать», чтобы заполнить данные уровня.
        </p>
      )}
    </div>
  );
}
