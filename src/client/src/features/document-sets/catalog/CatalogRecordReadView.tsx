import { useCommonDataEntry } from '@/shared/api/commonData';
import { useListEnumTypes } from '@/shared/api/enumTypes';
import { useListPrimitiveTypes } from '@/shared/api/primitiveTypes';
import { resolveEffectiveFields, type SchemaField } from '@/shared/api/schema';
import { isFieldRef, type CommonDataEntry, type DocumentType, type FieldRef } from '@/shared/api/types';
import { Button, LinkButton } from '@/shared/ui/Button';
import { CATALOG_RECORD, recordLink } from '@/shared/ui/recordRoutes';
import { apiError } from '@/shared/utils/apiError';
import { formatFieldValue, type FieldTypeDefs } from '@/shared/utils/fieldDisplay';
import { useNomenclatureContext } from '@/shared/api/nomenclatureGroups';
import { NomenclatureMemberships } from '../../common-data/NomenclatureMemberships';
import { FileField } from '../fields/FileField';
import { ImageField } from '../fields/ImageField';
import { ArchivedBanner } from './ArchiveParts';
import { useCatalogProxyData } from './useCatalogProxyData';

export function CatalogRecordReadView({ id, typeName, allDocTypes = [], onUnarchive, archiveBusy = false }: {
  id: string;
  typeName: string | undefined;
  allDocTypes?: DocumentType[];
  onUnarchive?: (entry: CommonDataEntry) => void;
  archiveBusy?: boolean;
}) {
  const record = useCommonDataEntry(id);
  const { data: directory } = useNomenclatureContext(true);
  const type = allDocTypes.find(item => item.id === record.data?.compositeTypeId);
  const { data: primitiveTypes } = useListPrimitiveTypes(!!type);
  const { data: enumTypes } = useListEnumTypes(!!type);
  const basis = useCatalogProxyData(record.data, !!type?.allowsProxy);
  if (record.isPending) return <p role="status" className="p-6">Загрузка записи…</p>;
  if (record.isError) return <div className="space-y-3 p-6">
    <p role="alert" className="text-error">{apiError(record.error, 'Не удалось прочитать запись')}</p>
    <Button variant="outlined" onClick={() => void record.refetch()}>Повторить чтение</Button>
  </div>;
  const { data } = record;
  return <div className="space-y-3 p-6">
    <h3 className="text-title-large">{data.displayName}</h3>
    {data.archived && <ArchivedBanner employee={false} busy={archiveBusy}
      onReturn={onUnarchive && (() => onUnarchive(data))} />}
    {typeName && <p className="text-body-medium text-on-surface-variant">{typeName}</p>}
    <NomenclatureMemberships id={data.id} name={data.displayName}
      declared={directory?.types.some(type => type.id === data.compositeTypeId) ?? false} />
    {basis.isLoading && <p role="status">Загрузка основы…</p>}
    {basis.isError && <p role="alert" className="text-error">{apiError(basis.error, 'Не удалось прочитать основу записи')}</p>}
    <ReadFields data={{ ...basis.data, ...data.data }} type={type} types={allDocTypes} defs={{ primitiveTypes, enumTypes }} />
  </div>;
}

type ReadSchema = { types: DocumentType[]; defs: FieldTypeDefs };

function ReadFields({ data, type, types, defs }: ReadSchema & {
  data: Record<string, unknown>; type?: DocumentType;
}) {
  const fields = new Map(type && resolveEffectiveFields(type, types).map(field => [field.key, field]));
  const keys = new Set([...fields.keys(), ...Object.keys(data)]);
  return <dl className="space-y-3 text-body-medium">
    {[...keys].filter(key => !key.startsWith('_') && data[key] != null).map(key => {
      const field = fields.get(key);
      return <div key={key}>
        <dt className="text-on-surface-variant">{field?.title || key}</dt>
        <dd className="break-words"><ReadValue value={data[key]} field={field} types={types} defs={defs} /></dd>
      </div>;
    })}
  </dl>;
}

function ReadValue({ value, field, types, defs }: ReadSchema & { value: unknown; field?: SchemaField }) {
  if (field?.type === 'file') return <FileField value={value} onChange={() => {}} readOnly />;
  if (field?.type === 'image') return <ImageField value={value} onChange={() => {}} readOnly />;
  if (field && isFieldRef(value)) return <ReadReference value={value} />;
  const nested = field?.typeId ? types.find(type => type.id === field.typeId) : undefined;
  if (field?.type === 'complex' && nested && isObject(value))
    return <ReadFields data={value} type={nested} types={types} defs={defs} />;
  if (field?.type === 'array' || field?.type === 'doc-array') {
    if (Array.isArray(value)) return <ol className="list-decimal space-y-3 pl-5">
      {value.map((item, index) => <li key={index}>
        {isFieldRef(item) ? <ReadReference value={item} />
          : nested && isObject(item) ? <ReadFields data={item} type={nested} types={types} defs={defs} />
            : rawValue(item)}
      </li>)}
    </ol>;
  }
  return field && typeof value !== 'object' ? formatFieldValue(field, value, defs) : rawValue(value);
}

function isObject(value: unknown): value is Record<string, unknown> {
  return value !== null && typeof value === 'object' && !Array.isArray(value);
}

function rawValue(value: unknown) {
  return typeof value === 'object' ? JSON.stringify(value) : String(value);
}

function ReadReference({ value }: { value: FieldRef }) {
  const id = value.$ref === 'catalog' ? value.entryId : undefined;
  const { data } = useCommonDataEntry(id);
  const label = data?.displayName || value.displayName || 'Ссылка';
  const link = data?.scope === 'System' ? recordLink(CATALOG_RECORD, data.id) : null;
  return link ? <LinkButton href={link.to}>{label}</LinkButton> : label;
}
