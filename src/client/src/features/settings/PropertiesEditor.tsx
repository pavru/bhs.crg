/**
 * Свойства типа: имя, код, родитель, признаки — часть страницы типов документов.
 *
 * Выделено из `DocumentTypesPage.tsx` (issue #1031). `getDescendantIds` оставлен приватным нарочно:
 * он нужен только выбору родителя — чтобы нельзя было замкнуть иерархию на себя.
 */
import { useState } from 'react';
import { apiError } from '@/shared/utils/apiError';
import { Switch } from '@/shared/ui/Switch';
import { TypePickerField } from '@/shared/ui/TypePickerField';
import { TextField } from '@/shared/ui/TextField';
import { Select, SelectItem } from '@/shared/ui/Select';
import { NO_ACCESS, useAccess } from '@/shared/api/access';
import { CORE_OWNER, keepingCurrent, offeredTypes, ownerOptions, ownerTitle } from '@/shared/api/typeOwners';
import { ConfirmDialog } from '@/shared/ui/ConfirmDialog';
import { countTemplatesUsingTypeCode } from '@/shared/api/typstUserLib';
import { useUpdateDocumentType, useSetDocumentTypeAbstract, useSetDocumentTypeAllowsProxy, useSetDocumentTypeOwner } from '@/shared/api/documentTypes';
import type { DocumentType } from '@/shared/api/types';
import { nextAutoKey } from './schemaConstants';
import { useRegisterEditor } from './typeEditorRegistry';
import { toParentPickTypes } from './documentTypeHelpers';

/** Строка переключателя: подпись с пояснением слева, переключатель в конце, высота 48 ([UI-69], [UI-70]). */
const SWITCH_ROW = 'flex min-h-12 max-w-xl items-center justify-between gap-4 select-none';

// ─── Properties editor ─────────────────────────────────────────────────────────

function getDescendantIds(id: string, allDocTypes: DocumentType[]): Set<string> {
  const result = new Set<string>();
  const stack = [id];
  while (stack.length > 0) {
    const curr = stack.pop()!;
    for (const dt of allDocTypes) {
      if (dt.parentId === curr && !result.has(dt.id)) {
        result.add(dt.id);
        stack.push(dt.id);
      }
    }
  }
  return result;
}

export function PropertiesEditor({ docType, allDocTypes }: { docType: DocumentType; allDocTypes: DocumentType[] }) {
  const [name, setName] = useState(docType.name);
  const [code, setCode] = useState(docType.code);
  const [parentId, setParentId] = useState(docType.parentId ?? '');
  const [error, setError] = useState('');
  const mutation = useUpdateDocumentType();
  const abstractMutation = useSetDocumentTypeAbstract();
  const proxyMutation = useSetDocumentTypeAllowsProxy();
  const ownerMutation = useSetDocumentTypeOwner();
  const { data: access } = useAccess();
  const [ownerError, setOwnerError] = useState('');

  const descendantIds = getDescendantIds(docType.id, allDocTypes);
  // В родители ПРЕДЛАГАЮТСЯ типы включённых модулей, но уже записанный родитель остаётся в
  // списке, даже если его модуль выключен: этим же списком пикер разрешает своё значение, и без
  // записанного родителя поле показало бы «— без родителя —» — наследование выглядело бы
  // потерянным.
  const candidates = allDocTypes.filter(
    dt => dt.kind === docType.kind && dt.id !== docType.id && !descendantIds.has(dt.id),
  );
  const eligibleParents = keepingCurrent(
    offeredTypes(candidates, access), candidates, parentId || docType.parentId);

  const editable = docType.definitionActions?.editMetadata === true;
  const dirty = editable && (name !== docType.name || code !== docType.code || parentId !== (docType.parentId ?? ''));

  // Код типа стабилен после создания (issue #355): у существующего типа переименование НЕ меняет код
  // (иначе ломаются ссылки/резолв, #59). Авто-код — только у нового (без id).
  function handleNameChange(v: string) {
    setCode(nextAutoKey(code, name, v, !docType.id));
    setName(v);
  }

  // Смена кода типа ломает вызовы «Код.имя» в шаблонах (issue #773): спрашиваем ДО сохранения,
  // сколько шаблонов затронуто. Typst сообщил бы об этом лишь при генерации документа — когда связь
  // с причиной уже не видна.
  const [codeWarning, setCodeWarning] = useState<{ count: number; onConfirm: () => void } | null>(null);

  // Сохранение параметров: бросает при ошибке — чтобы общий «Сохранить»/гард прервались (issue #197).
  async function save() {
    if (!dirty) return;
    if (!name.trim() || !code.trim()) { setError('Наименование и код обязательны'); throw new Error('validation'); }
    setError('');

    if (docType.id && code.trim() !== docType.code) {
      const used = await countTemplatesUsingTypeCode(docType.code).catch(() => 0);
      if (used > 0) {
        const confirmed = await new Promise<boolean>(resolve =>
          setCodeWarning({ count: used, onConfirm: () => resolve(true) }));
        setCodeWarning(null);
        if (!confirmed) throw new Error('rename-cancelled');
      }
    }

    try {
      await mutation.mutateAsync({ id: docType.id, name: name.trim(), code: code.trim(), parentId: parentId || null });
    } catch (err: unknown) {
      // Текст сервера, а не «Request failed with status code 409»: отказ называет КОНКРЕТНЫЙ тип
      // («опора типа ядра принадлежит модулю „id“»), и без него человеку нечего чинить.
      setError(apiError(err, 'Ошибка сохранения'));
      throw err;
    }
  }
  useRegisterEditor('props', dirty, save,
    () => { setName(docType.name); setCode(docType.code); setParentId(docType.parentId ?? ''); setError(''); });

  return (
    <form onSubmit={e => { e.preventDefault(); save().catch(() => { /* ошибка показана в форме */ }); }}
      className="space-y-3 pb-4 border-b border-outline-variant mb-4">
      <ConfirmDialog
        open={codeWarning !== null}
        onOpenChange={o => { if (!o) setCodeWarning(null); }}
        title="Сменить код типа?"
        description={
          <>
            Шаблонов, которые обращаются к блокам этого типа по коду{' '}
            <code className="font-mono">{docType.code}</code>: <b>{codeWarning?.count ?? 0}</b>.
            После смены кода эти вызовы перестанут разрешаться — префикс в них придётся заменить
            вручную. Typst сообщит об этом только при генерации документа.
          </>
        }
        confirmLabel="Сменить код"
        confirmDanger={false}
        onConfirm={() => codeWarning?.onConfirm()}
      />
      <p className="text-title-small text-on-surface-variant">Параметры типа</p>
      <div className="grid grid-cols-2 gap-3">
        <TextField label="Наименование" readOnly={!editable} value={editable ? name : docType.name} onChange={e => handleNameChange(e.target.value)} required />
        <TextField label="Код" readOnly={!editable} value={editable ? code : docType.code} onChange={e => setCode(e.target.value)}
          required spellCheck={false} className="font-mono" />
      </div>
      <TypePickerField className="w-full" label="Родительский тип" title="Родительский тип"
        disabled={!editable} placeholder="— без родителя —" clearable={{ label: 'Без родителя' }}
        types={toParentPickTypes(eligibleParents)} value={parentId || undefined}
        onChange={id => setParentId(id ?? '')} />
      {/* Владелец — мгновенная мутация, как прокси и абстрактность: это не часть формы параметров.
          Отказ сервера («опора ядра — ядро») показывается здесь же: ответ называет конкретный тип,
          и пересказывать его своими словами значило бы потерять это имя. */}
      <div>
        <Select label="Владелец" value={docType.module} disabled={!editable || ownerMutation.isPending}
          onValueChange={v => {
            setOwnerError('');
            ownerMutation.mutate({ id: docType.id, module: v },
              { onError: (e: unknown) => setOwnerError(apiError(e, 'Не удалось сменить владельца')) });
          }}>
          {ownerOptions(access ?? NO_ACCESS).map(o => <SelectItem key={o.code} value={o.code}>{o.title}</SelectItem>)}
        </Select>
        <p className="mt-1 text-body-small text-on-surface-variant">
          {docType.module === CORE_OWNER
            ? 'Тип ядра: остаётся в редакторе при любом наборе модулей.'
            : `Тип модуля «${ownerTitle(docType.module, access ?? NO_ACCESS)}»: при выключенном модуле не предлагается.`}
        </p>
        {ownerError && <p className="mt-1 text-body-small text-error">{ownerError}</p>}
      </div>
      {/* Прокси/абстрактность — отдельные мгновенные переключатели (не часть формы «Сохранить
          параметры»): каждый — своя мутация, применяется сразу по щелчку (issue #197 Фаза C).
          Строка 48, переключатель — в конце строки, как у MD3 ([UI-69]). */}
      <div className="flex flex-col pt-1">
        <label className={SWITCH_ROW}>
          <span className="min-w-0">
            <span className="block text-body-medium text-on-surface">Роль/прокси</span>
            <span className="block text-body-small text-on-surface-variant">Тип может подменять другой при генерации</span>
          </span>
          <Switch checked={docType.allowsProxy} label="Роль/прокси"
            disabled={!editable || proxyMutation.isPending}
            onChange={v => proxyMutation.mutate({ id: docType.id, allowsProxy: v })} />
        </label>
        {docType.kind === 'Document' && (
          <label className={SWITCH_ROW}>
            <span className="min-w-0">
              <span className="block text-body-medium text-on-surface">Абстрактный</span>
              <span className="block text-body-small text-on-surface-variant">Нельзя добавить в комплект напрямую</span>
            </span>
            <Switch checked={docType.isAbstract} label="Абстрактный"
              disabled={!editable || abstractMutation.isPending}
              onChange={v => abstractMutation.mutate({ id: docType.id, isAbstract: v })} />
          </label>
        )}
      </div>
      {error && <p className="text-body-small text-error">{error}</p>}
    </form>
  );
}
