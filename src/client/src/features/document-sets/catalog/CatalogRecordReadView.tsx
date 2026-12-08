import { useCommonDataEntry } from '@/shared/api/commonData';
import { Button } from '@/shared/ui/Button';
import { ArchivedMark } from '@/shared/ui/ArchivedMark';
import { apiError } from '@/shared/utils/apiError';
import { useNomenclatureContext } from '@/shared/api/nomenclatureGroups';
import { NomenclatureMemberships } from '../../common-data/NomenclatureMemberships';

export function CatalogRecordReadView({ id, typeName }: { id: string; typeName: string | undefined }) {
  const record = useCommonDataEntry(id);
  const { data: directory } = useNomenclatureContext(true);
  if (record.isPending) return <p role="status" className="p-6">Загрузка записи…</p>;
  if (record.isError) return <div className="space-y-3 p-6">
    <p role="alert" className="text-error">{apiError(record.error, 'Не удалось прочитать запись')}</p>
    <Button variant="outlined" onClick={() => void record.refetch()}>Повторить чтение</Button>
  </div>;
  const { data } = record;
  return <div className="space-y-3 p-6">
    <h3 className="text-title-large">{data.displayName}</h3>
    {data.archived && <ArchivedMark />}
    {typeName && <p className="text-body-medium text-on-surface-variant">{typeName}</p>}
    <NomenclatureMemberships id={data.id} name={data.displayName}
      declared={directory?.types.some(type => type.id === data.compositeTypeId) ?? false} />
    <dl className="space-y-3 text-body-medium">
      {Object.entries(data.data).filter(([name, value]) => !name.startsWith('_') && value != null)
        .map(([name, value]) => <div key={name}>
          <dt className="text-on-surface-variant">{name}</dt>
          <dd className="break-words">{typeof value === 'object' ? JSON.stringify(value) : String(value)}</dd>
        </div>)}
    </dl>
  </div>;
}
