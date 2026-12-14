import { useState, useMemo } from 'react';
import { Icon } from '@/shared/ui/Icon';
import { CircularProgress } from '@/shared/ui/CircularProgress';
import { Add, Database, Delete, Edit, PlayCircle, SpaceDashboard } from '@/shared/ui/icons';
import { MappingEditor } from './MappingEditor';
import { useCan } from '@/shared/api/access';
import { ApplyTemplateDialog } from './ApplyTemplateDialog';
import { BindingPreviewPanel } from './BindingPreviewPanel';
import {
  useAvailableDataSetFiles, useListDataSetBindings,
  useCreateDataSetBinding, useUpdateDataSetBinding, useDeleteDataSetBinding,
  useAutoMapDataSetSource, usePreviewDataSetBindings,
} from '@/shared/api/datasets';
import { DATA_SET_FORMAT_LABELS, SCOPE_LABELS, type DocumentInstance, type DocumentType, type DataSetBinding } from '@/shared/api/types';
import { resolveEffectiveFields, isScalarField, type SchemaField } from '@/shared/api/schema';
import { bindableFields } from '../fields/bindableFields';
import { parseSourceColumnNames, buildRefMappingByName, buildInlineMapping } from '@/shared/api/datasetHelpers';
import { StaleSourceAction } from '@/shared/ui/StaleSourceAction';
import { ruCount } from '@/shared/utils/pluralize';
import { Select, SelectGroup, SelectItem } from '@/shared/ui/Select';
import { IconButton } from '@/shared/ui/Button';
import { Card } from '@/shared/ui/Card';
/** Совместимость по наследованию: childId == ancestorId либо childId — потомок ancestorId по parentId. */
function isSameOrDescendant(childId: string, ancestorId: string, allDocTypes: DocumentType[]): boolean {
  let cur: string | null = childId;
  let guard = 0;
  while (cur && guard++ < 32) {
    if (cur === ancestorId) return true;
    cur = allDocTypes.find(t => t.id === cur)?.parentId ?? null;
  }
  return false;
}

/** Типы полей, куда можно направить материализованный источник (составная сущность/массив/ссылка). */
const MATERIALIZABLE_FIELD_TYPES: readonly string[] = ['array', 'doc-array', 'complex', 'doc-ref'];

/**
 * Эвристика режима составного поля при авто-маппинге (issue #374, фаза 3). Колонки кроют под-поля
 * составного типа → предложить @@inline (собрать объект); иначе колонка под имя самого поля → @@ref
 * по имени (найти в каталоге). Ничего не подошло — поле пропускаем (ручной выбор). Возвращает
 * { ключСоставногоПоля → токен }.
 */
function suggestComplexTokens(columnNames: string[], complexFields: SchemaField[], allDocTypes: DocumentType[]): Record<string, string> {
  const out: Record<string, string> = {};
  const norm = (s: string) => s.trim().toLowerCase();
  const findCol = (key: string, title: string) =>
    columnNames.find(c => norm(c) === norm(key) || (!!title && norm(c) === norm(title)))
    ?? columnNames.find(c => norm(c).includes(norm(key)) || norm(key).includes(norm(c)));
  for (const f of complexFields) {
    if (!f.typeId) continue;
    const ct = allDocTypes.find(dt => dt.id === f.typeId);
    const subs = ct ? resolveEffectiveFields(ct, allDocTypes).filter(sf => isScalarField(sf) && !sf.computed) : [];
    const fields: Record<string, string> = {};
    for (const sf of subs) { const col = findCol(sf.key, sf.title); if (col) fields[sf.key] = col; }
    if (Object.keys(fields).length > 0) { out[f.key] = buildInlineMapping(f.typeId, fields); continue; }
    const nameCol = findCol(f.key, f.title);
    if (nameCol) out[f.key] = buildRefMappingByName(f.typeId, nameCol);
  }
  return out;
}

function AddBindingPanel({
  instanceId,
  setId,
  schemaFields,
  allDocTypes,
  onDone,
}: {
  instanceId: string;
  setId: string;
  schemaFields: SchemaField[];
  allDocTypes: DocumentType[];
  onDone: () => void;
}) {
  const { data: availableFiles = [], isLoading: filesLoading } = useAvailableDataSetFiles(setId);

  const allSources = useMemo(() => {
    return availableFiles.flatMap(f => f.sources.map(s => ({ ...s, file: f })));
  }, [availableFiles]);

  const [sourceId, setSourceId] = useState('');
  const [mapping, setMappingState] = useState<Record<string, string>>({});
  const [targetFieldKey, setTargetFieldKey] = useState<string | null>(null);
  const [error, setError] = useState('');

  const autoMap = useAutoMapDataSetSource();
  const create = useCreateDataSetBinding();

  const selectedSource = allSources.find(s => s.id === sourceId);
  // Всё, что предлагается источнику, — из одного списка: расчётные и запертые поля сюда не
  // попадают (`bindableFields`). Списки НИЖЕ уезжают в авто-маппинг и в эвристику составных, а те
  // пишут `mapping` НАПРЯМУЮ, минуя редактор маппинга, — то есть фильтр там их не прикрывает.
  const openToSource = useMemo(() => bindableFields(schemaFields), [schemaFields]);
  // Цели табличного режима: inline-массив (`array`) и список ссылок на документы
  // (`doc-array`) — строки источника разворачиваются в объекты формы элемента-типа.
  const tabularFields = openToSource.filter(f => f.type === 'array' || f.type === 'doc-array');
  const scalarFields = openToSource.filter(f => isScalarField(f) && f.type !== 'file');

  // Материализованный источник (issue #19): привязка — типизированный указатель без маппинга.
  // Поля-цели — те, чей тип совместим (тип источника == тип поля или его потомок).
  const materializeTypeId = selectedSource?.materializeTypeId ?? null;
  const compatibleFields = useMemo(() =>
    materializeTypeId
      ? openToSource.filter(f => f.typeId && MATERIALIZABLE_FIELD_TYPES.includes(f.type)
          && isSameOrDescendant(materializeTypeId, f.typeId, allDocTypes))
      : [],
    [materializeTypeId, openToSource, allDocTypes]);

  async function handleSourceChange(id: string) {
    setSourceId(id);
    setMappingState({});
    setTargetFieldKey(null);
    if (!id) return;
    // Материализованный источник маппинга не требует (тип↔тип) — авто-маппинг пропускаем.
    if (allSources.find(s => s.id === id)?.materializeTypeId) return;
    try {
      const { mapping: m } = await autoMap.mutateAsync({
        sourceId: id,
        fields: scalarFields.map(f => ({ key: f.key, title: f.title })),
      });
      // Составные поля бэкенд-авто-маппинг не покрывает — предлагаем режим эвристикой (issue #374, Ф3).
      const cols = parseSourceColumnNames(allSources.find(s => s.id === id)?.cachedSchema ?? null);
      const complexSug = suggestComplexTokens(cols, openToSource.filter(f => f.type === 'complex' && f.typeId), allDocTypes);
      setMappingState({ ...m, ...complexSug });
    } catch { /* авто-маппинг необязателен */ }
  }

  async function handleSave() {
    if (!sourceId) { setError('Выберите источник'); return; }
    if (materializeTypeId && !targetFieldKey) { setError('Выберите поле-цель'); return; }
    setError('');
    try {
      // Материализованный источник — маппинг пустой (резолвер берёт маппинг с источника).
      await create.mutateAsync({ ownerId: instanceId, sourceId, targetFieldKey, mapping: materializeTypeId ? {} : mapping });
      onDone();
    } catch (err: unknown) {
      setError(err instanceof Error ? err.message : 'Ошибка');
    }
  }

  return (
    <Card variant="filled" flush className="p-4 gap-4">
      <div>
        <label className="block text-body-small font-medium mb-1 text-on-surface-variant">
          Источник данных
        </label>
        {filesLoading ? (
          <p className="text-body-small py-1 text-on-surface-variant">Загрузка...</p>
        ) : availableFiles.length === 0 ? (
          <p className="text-body-small py-1 text-on-surface-variant">
            Нет загруженных наборов данных. Загрузите файлы на странице «Наборы данных» или в панели комплекта/раздела/стройки.
          </p>
        ) : (
          <Select density="dense" aria-label="Источник данных" value={sourceId} onValueChange={handleSourceChange}
            placeholder="— выберите источник —">
            {availableFiles.map(f => (
              <SelectGroup key={f.id} label={`[${SCOPE_LABELS[f.scope]}] ${f.name} (${DATA_SET_FORMAT_LABELS[f.format]})`}>
                {f.sources.map(s => (
                  <SelectItem key={s.id} value={s.id}>{s.name}{s.cachedRowCount == null ? '' : ` · ${s.cachedRowCount} строк`}</SelectItem>
                ))}
              </SelectGroup>
            ))}
          </Select>
        )}
      </div>

      {selectedSource && (
        materializeTypeId ? (
          <div className="rounded-md border border-primary/40 bg-primary/5 p-3 space-y-2">
            <p className="text-body-small text-on-surface-variant">
              Источник материализуется в тип <b>{allDocTypes.find(t => t.id === materializeTypeId)?.name ?? '—'}</b>.
              Маппинг задан на источнике — выберите только поле-цель совместимого типа.
            </p>
            <Select density="dense" aria-label="Поле-цель" value={targetFieldKey ?? ''} onValueChange={key => setTargetFieldKey(key || null)}
              emptyItem="— выберите поле —">
              {compatibleFields.map(f => (
                <SelectItem key={f.key} value={f.key}>{f.title} ({f.key})</SelectItem>
              ))}
            </Select>
            {compatibleFields.length === 0 && (
              <p className="text-body-small text-warning">Нет полей документа, совместимых с типом источника.</p>
            )}
          </div>
        ) : (
          <MappingEditor
            source={selectedSource}
            schemaFields={schemaFields}
            tabularFields={tabularFields}
            allDocTypes={allDocTypes}
            mapping={mapping}
            targetFieldKey={targetFieldKey}
            onChange={(m, t) => { setMappingState(m); setTargetFieldKey(t); }}
          />
        )
      )}

      {error && <p className="text-body-small text-error">{error}</p>}

      <div className="flex gap-2">
        <button
          onClick={handleSave}
          disabled={!sourceId || create.isPending}
          className="px-3 py-1.5 rounded-sm text-body-medium font-medium text-on-primary disabled-container bg-primary"
        >
          {create.isPending ? 'Сохранение...' : 'Сохранить привязку'}
        </button>
        <button
          onClick={onDone}
          className="px-3 py-1.5 rounded-sm text-body-medium font-medium text-on-surface-variant bg-surface-container"
        >
          Отмена
        </button>
      </div>
    </Card>
  );
}

function BindingRow({
  binding,
  schemaFields,
  allDocTypes,
  instanceId, canEdit,
}: {
  canEdit: boolean;
  binding: DataSetBinding;
  schemaFields: SchemaField[];
  allDocTypes: DocumentType[];
  instanceId: string;
}) {
  const [editing, setEditing] = useState(false);
  const [mapping, setMappingState] = useState<Record<string, string>>(binding.mapping ?? {});
  const [targetFieldKey, setTargetFieldKey] = useState<string | null>(binding.targetFieldKey);
  const [confirming, setConfirming] = useState(false);

  const update = useUpdateDataSetBinding();
  const del = useDeleteDataSetBinding();
  const autoMap = useAutoMapDataSetSource();

  const source = binding.source;
  const file = source?.file;
  // Цели табличного режима: inline-массив (`array`) и список ссылок на документы
  // (`doc-array`) — строки источника разворачиваются в объекты формы элемента-типа.
  // Тем же правилом, что и в панели добавления: авто-маппинг и эвристика составных пишут
  // `mapping` напрямую, мимо редактора маппинга.
  const openToSource = bindableFields(schemaFields);
  const tabularFields = openToSource.filter(f => f.type === 'array' || f.type === 'doc-array');
  const scalarFields = openToSource.filter(f => isScalarField(f) && f.type !== 'file');

  async function handleAutoRemap() {
    if (!source) return;
    const { mapping: m } = await autoMap.mutateAsync({
      sourceId: source.id,
      fields: scalarFields.map(f => ({ key: f.key, title: f.title })),
    });
    // Составные поля — эвристика режима (issue #374, Ф3).
    const cols = parseSourceColumnNames(source.cachedSchema);
    const complexSug = suggestComplexTokens(cols, openToSource.filter(f => f.type === 'complex' && f.typeId), allDocTypes);
    setMappingState({ ...m, ...complexSug });
  }

  async function handleSave() {
    await update.mutateAsync({ id: binding.id, ownerId: instanceId, targetFieldKey, mapping });
    setEditing(false);
  }

  async function handleDelete() {
    await del.mutateAsync({ id: binding.id, ownerId: instanceId });
  }

  const mappedCount = Object.keys(mapping).filter(k => mapping[k]).length;

  return (
    <div className="border-b border-outline-variant last:border-0">
      <div className="flex items-center gap-2 px-4 py-3">
        <Icon icon={Database} size={18} className="text-primary shrink-0" />
        <div className="flex-1 min-w-0">
          <div className="text-body-medium font-medium truncate text-on-surface">
            {source?.name ?? '—'}
          </div>
          <div className="flex items-center gap-2 mt-0.5 flex-wrap">
            <span className="text-body-small text-on-surface-variant">
              {file?.name} · {source?.materializeTypeId
                ? `материализация → ${allDocTypes.find(t => t.id === source.materializeTypeId)?.name ?? 'тип'}`
                : `${ruCount(mappedCount, 'поле привязано', 'поля привязано', 'полей привязано')}`}
              {targetFieldKey && ` · таблица: ${targetFieldKey}`}
            </span>
          </div>
        </div>
        <StaleSourceAction source={source} canEdit={canEdit} />
        {canEdit && (
          <>
            <IconButton label="Редактировать маппинг" onClick={() => setEditing(e => !e)} icon={Edit} />
            {!confirming ? (
              <IconButton label="Удалить" danger onClick={() => setConfirming(true)} icon={Delete} />
            ) : (
              <div className="flex items-center gap-1.5 text-body-small">
                <button onClick={handleDelete} disabled={del.isPending}
                  className="px-2 py-0.5 rounded-xs text-on-error text-body-small bg-error">
                  Да
                </button>
                <button onClick={() => setConfirming(false)}
                  className="px-2 py-0.5 rounded-xs text-body-small bg-surface-container text-on-surface-variant">
                  Нет
                </button>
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
            <button onClick={handleSave} disabled={update.isPending}
              className="px-3 py-1.5 rounded-sm text-body-medium font-medium text-on-primary bg-primary">
              {update.isPending ? 'Сохранение...' : 'Сохранить'}
            </button>
            <button onClick={handleAutoRemap} disabled={autoMap.isPending}
              className="px-3 py-1.5 rounded-sm text-body-medium font-medium text-on-surface-variant bg-surface-container">
              Авто-маппинг
            </button>
            <button onClick={() => setEditing(false)}
              className="px-3 py-1.5 rounded-sm text-body-medium font-medium text-on-surface-variant">
              Отмена
            </button>
          </div>
        </div>
      )}
    </div>
  );
}

export function DataSetsTab({ instance, setId, schemaFields, allDocTypes, docType }: {
  instance: DocumentInstance; setId: string; schemaFields: SchemaField[];
  allDocTypes: DocumentType[]; docType: DocumentType | undefined;
}) {
  const canEdit = useCan().permission('core.datasets.edit');
  const { data: bindings = [], isLoading } = useListDataSetBindings({ ownerId: instance.id });
  const [adding, setAdding] = useState(false);
  const [applyingTemplate, setApplyingTemplate] = useState(false);
  const [showPreview, setShowPreview] = useState(false);
  const { data: previewResults, isFetching: previewing, refetch: runPreview, error: previewError } = usePreviewDataSetBindings({ ownerId: instance.id });

  async function handlePreview() {
    setShowPreview(true);
    await runPreview();
  }

  if (isLoading) return <div className="py-6 text-center text-body-medium text-on-surface-variant">Загрузка...</div>;

  return (
    <div className="space-y-4">
      <Card flush>
        {bindings.length === 0 && !(canEdit && adding) ? (
          <div className="p-6 text-center text-body-medium text-on-surface-variant">
            Нет привязок к наборам данных
          </div>
        ) : (
          <div>
            {bindings.map(b => (
              <BindingRow
                key={b.id}
                binding={b}
                schemaFields={schemaFields}
                allDocTypes={allDocTypes}
                instanceId={instance.id} canEdit={canEdit}
              />
            ))}
          </div>
        )}
      </Card>

      {canEdit && adding ? (
        <AddBindingPanel
          instanceId={instance.id}
          setId={setId}
          schemaFields={schemaFields}
          allDocTypes={allDocTypes}
          onDone={() => setAdding(false)}
        />
      ) : (
        <div className="flex items-center gap-3 flex-wrap">
          {canEdit && (
            <>
              <button
                onClick={() => setAdding(true)}
                className="flex items-center gap-2 text-body-medium font-medium px-3 py-2 rounded-sm transition-colors text-on-primary-container bg-primary-container"
              >
                <Icon icon={Add} size={18} /> Добавить источник данных
              </button>
              <button
                onClick={() => setApplyingTemplate(true)}
                className="flex items-center gap-2 text-body-medium font-medium px-3 py-2 rounded-sm transition-colors text-on-surface-variant bg-surface-container"
              >
                <Icon icon={SpaceDashboard} size={18} /> Из шаблона
              </button>
            </>
          )}
          {bindings.length > 0 && (
            <button
              onClick={handlePreview}
              disabled={previewing}
              className="flex items-center gap-2 text-body-medium font-medium px-3 py-2 rounded-sm transition-colors disabled-container text-on-surface-variant bg-surface-container"
            >
              {previewing
                ? <CircularProgress size={18} />
                : <Icon icon={PlayCircle} size={18} />
              }
              {previewing ? 'Проверка...' : 'Проверить данные'}
            </button>
          )}
        </div>
      )}

      {showPreview && (
        <div className="space-y-2">
          <div className="flex items-center justify-between">
            <span className="text-title-small text-on-surface-variant">
              Результат проверки
            </span>
            <button
              onClick={() => setShowPreview(false)}
              className="text-body-small text-on-surface-variant"
            >
              Скрыть
            </button>
          </div>
          {previewing ? (
            <div className="py-4 text-center text-body-medium text-on-surface-variant">
              <CircularProgress size={18} className="inline-block mr-2" />
              Загрузка и разбор файлов...
            </div>
          ) : previewError ? (
            <p className="text-body-small text-error">
              {previewError instanceof Error ? previewError.message : 'Ошибка проверки'}
            </p>
          ) : previewResults ? (
            <BindingPreviewPanel results={previewResults} />
          ) : null}
        </div>
      )}

      <p className="text-body-small text-on-surface-variant">
        Данные загружаются из файлов (System или Комплект) и подставляются при каждой генерации.
        Управление файлами — в разделе «Наборы данных».
      </p>

      {canEdit && applyingTemplate && (
        <ApplyTemplateDialog
          instanceId={instance.id}
          setId={setId}
          docType={docType}
          onDone={() => setApplyingTemplate(false)}
          onClose={() => setApplyingTemplate(false)}
        />
      )}
    </div>
  );
}
