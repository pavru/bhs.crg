import { useState } from 'react';
import { useCan } from '@/shared/api/access';
import type { TransitionCatalog } from '@/shared/api/coreCatalogTransition';
import { Button } from '@/shared/ui/Button';
import { Modal } from '@/shared/ui/Modal';
import { SegmentedButton } from '@/shared/ui/SegmentedButton';
import { CatalogTransitionQueue } from './CatalogTransitionQueue';

const catalogs = [
  { value: 'nomenclature', label: 'Номенклатура', permission: 'core.catalog.edit' },
  { value: 'work-types', label: 'Виды работ', permission: 'core.worktypes.edit' },
] as const;

export function CatalogTransitionAction() {
  const can = useCan();
  const allowed = catalogs.filter(catalog => can.permission(catalog.permission));
  if (!can.permission('core.catalog.read') || !can.permission('core.types.edit') || !allowed.length) return null;

  return <TransitionDialog key={allowed.map(catalog => catalog.value).join(',')}
    allowed={allowed} canReadUnits={can.permission('core.units.edit')} />;
}

function TransitionDialog({ allowed, canReadUnits }: Readonly<{
  allowed: (typeof catalogs)[number][];
  canReadUnits: boolean;
}>) {
  const [active, setActive] = useState<TransitionCatalog | null>(null);
  const current = allowed.find(catalog => catalog.value === active);

  return <>
    <Button variant="outlined" onClick={() => setActive(allowed[0].value)}>Сверка справочников</Button>
    <Modal open={!!current} onOpenChange={open => { if (!open) setActive(null); }}
      title="Сверка справочников" wide nothingToLose>
      {current && <div className="space-y-4">
        {allowed.length > 1 && <SegmentedButton aria-label="Семейство справочника" items={allowed}
          value={current.value} onChange={setActive} />}
        <CatalogTransitionQueue key={current.value} catalog={current.value} label={current.label} canReadUnits={canReadUnits} />
      </div>}
    </Modal>
  </>;
}
