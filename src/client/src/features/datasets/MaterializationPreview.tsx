import { useMemo } from 'react';
import { useCan } from '@/shared/api/access';
import { useListDocumentTypes } from '@/shared/api/documentTypes';
import { useMaterializePreview } from '@/shared/api/datasets';
import { resolveEffectiveFields, type SchemaField } from '@/shared/api/schema';
import type { DocumentType } from '@/shared/api/types';
import { isFileAttachment, formatBytes } from '@/shared/api/attachments';
import { apiError } from '@/shared/utils/apiError';
import { DataGrid, type DataGridColumn } from '@/shared/ui/DataGrid';
import { dtCard } from '@/shared/ui/dataTable';
import { Icon } from '@/shared/ui/Icon';
import { Warning } from '@/shared/ui/icons';
import { Modal, ModalExit } from '@/shared/ui/Modal';
import { buildPreviewModel, getPath, type LeafCol } from './materializePreviewModel';

const NO_FIELDS: SchemaField[] = [];
const NO_TYPES: DocumentType[] = [];

export function SavedMaterializationPreviewDialog({ sourceId, sourceName, onClose }: {
  sourceId: string; sourceName: string; onClose: () => void;
}) {
  const preview = useMaterializePreview(sourceId, undefined, null, true);
  const canReadTypes = useCan().permission('core.types.read');
  const { data: types = NO_TYPES } = useListDocumentTypes(undefined, canReadTypes);
  const type = types.find(t => t.id === preview.data?.typeId);
  const fields = useMemo(() => type ? resolveEffectiveFields(type, types) : NO_FIELDS, [type, types]);

  return (
    <Modal open wide onOpenChange={open => { if (!open) onClose(); }}
      title={`Предпросмотр материализации «${sourceName}»`} footer={<ModalExit />}>
      <MaterializationPreview preview={preview} effectiveFields={fields} />
    </Modal>
  );
}

export function MaterializationPreview({ preview, effectiveFields }: {
  preview: ReturnType<typeof useMaterializePreview>;
  effectiveFields: SchemaField[];
}) {
  // Модель предпросмотра (issue #393): разворачиваем вложенные объекты в колонки-листья (столбец на
  // лист = прямое «колонка источника → поле»); single-child unwrap разматывает общий верхний ключ
  // (кейс union — поля варианта показываются напрямую, имя — подписью над таблицей); двухэтажная шапка.
  const previewModel = useMemo(
    () => buildPreviewModel(
      preview.data?.rows ?? [],
      key => effectiveFields.find(f => f.key === key)?.title,
    ),
    [preview.data, effectiveFields],
  );
  // Колонка варианта нужна только когда вариант вообще выбирается построчно.
  const variantColumn = !!preview.data?.variants?.some(v => v !== null);
  const variantTitle = (key: string | null | undefined) =>
    key ? effectiveFields.find(f => f.key === key)?.title ?? key : '—';
  // Двухэтажная шапка: поля вложенного объекта стоят под его именем. Вариант — ПЕРВОЙ колонкой: в этом
  // режиме он и есть главное, что хочет увидеть человек, а имена полей у вариантов совпадают.
  const previewColumns: DataGridColumn<Record<string, unknown>>[] = [
    ...(variantColumn ? [{ key: '__variant', label: 'Вариант',
      cell: (_: Record<string, unknown>, i: number) => <span className="text-on-surface-variant">{variantTitle(preview.data?.variants?.[i])}</span> }] : []),
    ...previewModel.groups.flatMap(g => g.leaves.map((l): DataGridColumn<Record<string, unknown>> => ({
      key: l.key, label: leafLabel(l), hint: l.key, wrap: true,
      group: g.parentKey ? { key: g.parentKey, label: lastSeg(g.parentKey), hint: g.parentKey } : undefined,
      cell: row => <span className="text-on-surface-variant">{renderCell(getPath(row, l.path))}</span>,
    }))),
  ];

  return (
    // Карточка не прокручивается сама: прокручивается сетка, и её шапка остаётся на месте, а
    // пропущенные строки и их число — под ней, видны при любой прокрутке.
    <div className={`${dtCard} max-h-72 flex flex-col`}>
      {preview.isLoading ? (
        <p className="text-body-small text-on-surface-variant p-3">Загрузка…</p>
      ) : preview.isError ? (
        <p role="alert" className="text-body-small text-error p-3">{apiError(preview.error, 'Не удалось загрузить предпросмотр')}</p>
      ) : preview.data?.error ? (
        <p className="text-body-small text-error p-3">{preview.data.error}</p>
      ) : preview.data && preview.data.rows.length > 0 ? (
        previewModel.leaves.length === 0 ? (
          <p className="text-body-small text-on-surface-variant p-3">Нет заполненных полей.</p>
        ) : (
          <>
            {previewModel.unwrappedLabel && (
              <p className="text-label-small text-on-surface-variant px-2 pt-2">Вариант: <span className="text-on-surface-variant">{previewModel.unwrappedLabel}</span></p>
            )}
            <DataGrid framed={false} density="compact" className="min-h-0" columns={previewColumns} rows={previewModel.rows} />
          </>
        )
      ) : (
        <p className="text-body-small text-on-surface-variant p-3">Нет строк.</p>
      )}
      {/* Пропущенные видны ВСЕГДА, а не по раскрытию: строка, не доехавшая до реестра, —
          это и есть то, ради чего предпросмотр открывают. */}
      {!!preview.data?.skipped?.length && (
        <div className="px-2 py-1.5 border-t border-outline-variant space-y-0.5">
          <p className="text-label-small text-warning flex items-center gap-1">
            <Icon icon={Warning} size={18} /> Пропущено строк: {preview.data.skipped.length}
          </p>
          {preview.data.skipped.slice(0, 8).map(sk => (
            <p key={sk.rowNumber} className="text-label-small text-on-surface-variant">
              строка {sk.rowNumber}
              {sk.value ? <> · <span className="text-on-surface-variant">{sk.value}</span></> : null} — {sk.reason}
            </p>
          ))}
          {preview.data.skipped.length > 8 && (
            <p className="text-label-small text-on-surface-variant">…и ещё {preview.data.skipped.length - 8}</p>
          )}
        </div>
      )}
      {preview.data && <p className="text-label-small text-on-surface-variant px-2 py-1">Всего строк: {preview.data.totalRows}</p>}
    </div>
  );
}

function renderCell(v: unknown) {
  if (v == null) return <span className="text-on-surface-variant">—</span>;
  if (isFileAttachment(v)) return <span>{v.fileName} <span className="text-on-surface-variant">({formatBytes(v.size)})</span></span>;
  // Массивы/doc-array — сводкой (issue #393): «одна материализованная строка = один ряд», не разворачиваем.
  if (Array.isArray(v)) return <span className="text-on-surface-variant">▦ {v.length} элем.</span>;
  if (typeof v === 'object') return <span className="text-on-surface-variant">{JSON.stringify(v)}</span>;
  return String(v);
}

const leafLabel = (l: LeafCol) => l.path[l.path.length - 1];
const lastSeg = (key: string) => key.split('.').pop() ?? key;
