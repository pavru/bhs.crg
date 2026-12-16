import { useMemo, useState } from 'react';
import { Icon } from '@/shared/ui/Icon';
import { Add, Database, Delete, Edit } from '@/shared/ui/icons';
import { IconButton } from '@/shared/ui/Button';
import { StaleSourceAction } from '@/shared/ui/StaleSourceAction';
import { ruCount } from '@/shared/utils/pluralize';
import {
  useListDataSetFiles, useAvailableDataSetFiles,
  useCreateDataSetBinding, useUpdateDataSetBinding, useDeleteDataSetBinding, useAutoMapDataSetSource,
} from '@/shared/api/datasets';
import { useCan } from '@/shared/api/access';
import { MappingEditor } from '@/features/document-sets/editor/MappingEditor';
import type { CatalogScope, DataSetBinding, DataSetFile, DocumentType } from '@/shared/api/types';
import { DATA_SET_FORMAT_LABELS, SCOPE_LABELS } from '@/shared/api/types';
import { isScalarField, type SchemaField } from '@/shared/api/schema';
import { bindableFields } from '@/features/document-sets/fields';
import { Select, SelectGroup, SelectItem } from '@/shared/ui/Select';
import { Card } from '@/shared/ui/Card';

/// Записи каталога не всегда живут внутри комплекта (System/Section/Construction-скоуп
/// без setId) — для них берём файлы своего уровня ВМЕСТЕ с родительскими (issue #721).
/// Раньше здесь подмешивался только System, и запись раздела не видела наборов своей стройки —
/// хотя экран наборов того же раздела их предлагает. Третий список того же самого: цепочку
/// считает сервер, чтобы все три отвечали одинаково.
function useEntryAvailableFiles(setId: string | undefined, scope: CatalogScope, scopeId: string | null) {
  const chain = useAvailableDataSetFiles(setId ?? '');
  const own = useListDataSetFiles(scope, scopeId ?? undefined, true);
  if (setId) return { data: chain.data ?? [], isLoading: chain.isLoading };
  return { data: own.data ?? [], isLoading: own.isLoading };
}

function AddEntryBindingPanel({
  entryId, files, schemaFields, allDocTypes, onDone,
}: {
  entryId: string; files: DataSetFile[]; schemaFields: SchemaField[]; allDocTypes: DocumentType[];
  onDone: () => void;
}) {
  const allSources = useMemo(() => files.flatMap(f => f.sources.map(s => ({ ...s, file: f }))), [files]);
  const [sourceId, setSourceId] = useState('');
  const [mapping, setMappingState] = useState<Record<string, string>>({});
  const [targetFieldKey, setTargetFieldKey] = useState<string | null>(null);
  const [error, setError] = useState('');

  const autoMap = useAutoMapDataSetSource();
  const create = useCreateDataSetBinding();

  const selectedSource = allSources.find(s => s.id === sourceId);
  // Тем же правилом, что и редактор маппинга: запертые поля (ТЗ CORE-20.2) в кандидаты не идут.
  // Привязку сюда сервер сливает В ДАННЫЕ до охраны записи, и запись каталога переставала бы
  // сохраняться вовсе — пока привязку не снимут в этой самой панели, о которой из формы догадаться
  // нечем. Авто-маппинг ниже пишет `mapping` напрямую, минуя редактор, — поэтому фильтр и здесь.
  const bindable = bindableFields(schemaFields);
  const tabularFields = bindable.filter(f => f.type === 'array' || f.type === 'doc-array');
  const scalarFields = bindable.filter(f => isScalarField(f) && f.type !== 'file');

  async function handleSourceChange(id: string) {
    setSourceId(id);
    setMappingState({});
    setTargetFieldKey(null);
    if (!id) return;
    try {
      const { mapping: m } = await autoMap.mutateAsync({
        sourceId: id,
        fields: scalarFields.map(f => ({ key: f.key, title: f.title })),
      });
      setMappingState(m);
    } catch { /* авто-маппинг необязателен */ }
  }

  async function handleSave() {
    if (!sourceId) { setError('Выберите источник'); return; }
    setError('');
    try {
      await create.mutateAsync({ ownerId: entryId, sourceId, targetFieldKey, mapping });
      onDone();
    } catch (err: unknown) {
      setError(err instanceof Error ? err.message : 'Ошибка');
    }
  }

  return (
    <Card variant="filled" flush className="p-4 gap-4">
      <div>
        <label className="block text-body-small font-medium mb-1 text-on-surface-variant">Источник данных</label>
        {files.length === 0 ? (
          <p className="text-body-small py-1 text-on-surface-variant">
            Нет загруженных наборов данных. Загрузите файлы на странице «Наборы данных».
          </p>
        ) : (
          <Select density="dense" aria-label="Источник данных" value={sourceId} onValueChange={handleSourceChange}
            placeholder="— выберите источник —">
            {files.map(f => (
              <SelectGroup key={f.id} label={`[${SCOPE_LABELS[f.scope]}] ${f.name} (${DATA_SET_FORMAT_LABELS[f.format]})`}>
                {f.sources.map(s => (
                  /*
                   * Источник опубликованного набора к ЗАПИСИ общих данных не привязывается
                   * (ТЗ CORE-24.2, issue #965): сохранение записи положило бы отобранные по правам
                   * строки прямо в её данные, и там они пережили бы отзыв права.
                   *
                   * Заперт с причиной, а не спрятан: исчезнувший пункт читается как поломка — человек
                   * видел набор на странице наборов и пошёл бы искать, куда он делся. Причина стоит в
                   * самом пункте: подсказку у пункта списка видно не везде.
                   */
                  <SelectItem key={s.id} value={s.id} disabled={f.format === 'System'}>
                    {s.name}{s.cachedRowCount == null ? '' : ` · ${s.cachedRowCount} строк`}
                    {f.format === 'System' ? ' — отбор по правам: к записи не привязывается' : ''}
                  </SelectItem>
                ))}
              </SelectGroup>
            ))}
          </Select>
        )}
      </div>

      {selectedSource && (
        <MappingEditor
          source={selectedSource}
          schemaFields={schemaFields}
          tabularFields={tabularFields}
          allDocTypes={allDocTypes}
          mapping={mapping}
          targetFieldKey={targetFieldKey}
          onChange={(m, t) => { setMappingState(m); setTargetFieldKey(t); }}
        />
      )}

      {error && <p className="text-body-small text-error">{error}</p>}

      <div className="flex gap-2">
        <button
          type="button"
          onClick={handleSave}
          disabled={!sourceId || create.isPending}
          className="px-3 py-1.5 rounded-sm text-body-medium font-medium text-on-primary disabled-container bg-primary"
        >
          {create.isPending ? 'Сохранение...' : 'Сохранить привязку'}
        </button>
        <button type="button" onClick={onDone} className="px-3 py-1.5 rounded-sm text-body-medium font-medium text-on-surface-variant bg-surface-container">
          Отмена
        </button>
      </div>
    </Card>
  );
}

function EntryBindingRow({
  binding, entryId, schemaFields, allDocTypes, canEdit,
}: {
  canEdit: boolean;
  binding: DataSetBinding; entryId: string; schemaFields: SchemaField[]; allDocTypes: DocumentType[];
}) {
  const [editing, setEditing] = useState(false);
  const [mapping, setMappingState] = useState<Record<string, string>>(binding.mapping ?? {});
  const [targetFieldKey, setTargetFieldKey] = useState<string | null>(binding.targetFieldKey);
  const [confirming, setConfirming] = useState(false);

  const update = useUpdateDataSetBinding();
  const del = useDeleteDataSetBinding();

  const source = binding.source;
  const file = source?.file;
  const tabularFields = bindableFields(schemaFields).filter(f => f.type === 'array' || f.type === 'doc-array');
  const mappedCount = Object.keys(mapping).filter(k => mapping[k]).length;

  async function handleSave() {
    await update.mutateAsync({ id: binding.id, ownerId: entryId, targetFieldKey, mapping });
    setEditing(false);
  }
  async function handleDelete() {
    await del.mutateAsync({ id: binding.id, ownerId: entryId });
  }

  return (
    <div className="border-b border-outline-variant last:border-0">
      <div className="flex items-center gap-2 px-4 py-3">
        <Icon icon={Database} size={18} className="text-primary shrink-0" />
        <div className="flex-1 min-w-0">
          <div className="text-body-medium font-medium truncate text-on-surface">{source?.name ?? '—'}</div>
          <div className="text-body-small text-on-surface-variant mt-0.5">
            {file?.name} · {source?.materializeTypeId
              ? `материализация → ${allDocTypes.find(t => t.id === source.materializeTypeId)?.name ?? 'тип'}`
              : `${ruCount(mappedCount, 'поле привязано', 'поля привязано', 'полей привязано')}`}
            {targetFieldKey && ` · таблица: ${targetFieldKey}`}
          </div>
        </div>
        {/* Тот же признак и то же действие, что в форме документа (issue #815): строки привязок у
            каталога и документа свои, но расходиться им в этом нельзя. */}
        <StaleSourceAction source={source} canEdit={canEdit} />
        {canEdit && (
          <>
            <IconButton label="Редактировать маппинг" onClick={() => setEditing(e => !e)} icon={Edit} />
            {!confirming ? (
              <IconButton label="Удалить" danger onClick={() => setConfirming(true)} icon={Delete} />
            ) : (
              <div className="flex items-center gap-1.5 text-body-small">
                <button type="button" onClick={handleDelete} disabled={del.isPending} className="px-2 py-0.5 rounded-xs text-on-error text-body-small bg-error">Да</button>
                <button type="button" onClick={() => setConfirming(false)} className="px-2 py-0.5 rounded-xs text-body-small bg-surface-container text-on-surface-variant">Нет</button>
              </div>
            )}
          </>
        )}
      </div>

      {canEdit && editing && source && (
        <div className="px-4 pb-4 space-y-3">
          <MappingEditor
            source={source}
            schemaFields={schemaFields}
            tabularFields={tabularFields}
            allDocTypes={allDocTypes}
            mapping={mapping}
            targetFieldKey={targetFieldKey}
            onChange={(m, t) => { setMappingState(m); setTargetFieldKey(t); }}
          />
          <div className="flex gap-2">
            <button type="button" onClick={handleSave} disabled={update.isPending} className="px-3 py-1.5 rounded-sm text-body-medium font-medium text-on-primary bg-primary">
              {update.isPending ? 'Сохранение...' : 'Сохранить'}
            </button>
            <button type="button" onClick={() => setEditing(false)} className="px-3 py-1.5 rounded-sm text-body-medium font-medium text-on-surface-variant">
              Отмена
            </button>
          </div>
        </div>
      )}
    </div>
  );
}

export function EntryDataSetBindings({
  entryId, bindings, schemaFields, allDocTypes, setId, scope, scopeId,
}: {
  entryId: string; bindings: DataSetBinding[]; schemaFields: SchemaField[]; allDocTypes: DocumentType[];
  setId?: string; scope: CatalogScope; scopeId: string | null;
}) {
  const canEdit = useCan().permission('core.datasets.edit');
  const [adding, setAdding] = useState(false);
  const { data: files } = useEntryAvailableFiles(setId, scope, scopeId);

  return (
    <Card title="Наборы данных">
      {/* Строки привязок — до краёв карточки, разделителем между собой (у строки свой нижний край). */}
      {bindings.length > 0 && (
        <div className="-mx-4 mb-2 border-y border-outline-variant">
          {bindings.map(b => (
            <EntryBindingRow key={b.id} binding={b} entryId={entryId} schemaFields={schemaFields} allDocTypes={allDocTypes} canEdit={canEdit} />
          ))}
        </div>
      )}

      {canEdit && (adding ? (
        <AddEntryBindingPanel
          entryId={entryId} files={files} schemaFields={schemaFields} allDocTypes={allDocTypes}
          onDone={() => setAdding(false)}
        />
      ) : (
        <button type="button" onClick={() => setAdding(true)}
          className="flex items-center gap-1.5 text-body-medium text-primary state-layer">
          <Icon icon={Add} size={18} /> Привязать источник данных
        </button>
      ))}
    </Card>
  );
}
