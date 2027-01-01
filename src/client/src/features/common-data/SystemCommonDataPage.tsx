import { useNavigate } from 'react-router';
import { useCan } from '@/shared/api/access';
import { CLASSIFICATION_TREES_PATH } from '@/shared/api/classificationTrees';
import { Button } from '@/shared/ui/Button';
import { useListDocumentTypes } from '@/shared/api/documentTypes';
import { CatalogResource } from '../document-sets/catalog/CatalogResource';
import { PageHeader } from '@/shared/ui/PageHeader';
import { useSystemCatalog } from '@/shared/api/systemCatalog';
import { ONEC_NOMENCLATURE_READ } from '@/shared/api/onecNomenclature';
import { apiError } from '@/shared/utils/apiError';
import { CatalogTransitionAction } from './CatalogTransitionAction';

/**
 * Системный каталог общих данных (scope='System', приоритет 5). Тонкая обёртка над общим
 * `CatalogResource` (issue #210, ось видимости — единый браузер каталога на всех уровнях scope).
 */
export function SystemCommonDataPage() {
  const navigate = useNavigate();
  const can = useCan();
  const { data: allDocTypes = [] } = useListDocumentTypes(undefined, can.permission('core.types.read'));
  const catalog = useSystemCatalog(true);
  return (
    <div className="@container/catalog px-6 py-4">
      <PageHeader title="Системный каталог" subtitle="Общие данные, доступные во всех проектах (приоритет 5)"
        className="mb-4" actions={<>
          <Button variant="outlined" onClick={() => void navigate(CLASSIFICATION_TREES_PATH)}>Деревья групп</Button>
          <CatalogTransitionAction />
          {can.permission('core.catalog.read') && ONEC_NOMENCLATURE_READ.some(code => can.permission(code)) &&
            <Button variant="tonal" onClick={() => void navigate('/common-data/onec-nomenclature')}>Сопоставление с 1С</Button>}
        </>} />
      {catalog.isPending && <p role="status">Загрузка каталога…</p>}
      {catalog.isError && <div className="space-y-2">
        <p role="alert" className="text-error">{apiError(catalog.error, 'Не удалось прочитать системный каталог')}</p>
        <Button variant="outlined" loading={catalog.isFetching} onClick={() => void catalog.refetch()}>Повторить чтение</Button>
      </div>}
      {catalog.data && <CatalogResource scope="System" scopeId={null} allDocTypes={allDocTypes}
        system={catalog.data} projectionUnavailable={catalog.isError} />}
    </div>
  );
}
