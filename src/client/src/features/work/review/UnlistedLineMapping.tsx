import { materialName, type EntryCatalogScope } from '@/shared/api/workEntryCatalog';
import type { BindingReport } from '@/shared/api/workUnlisted';
import { WorkCatalogPicker } from '@/shared/ui/WorkCatalogPicker';
import { WorkTypePicker } from '@/shared/ui/WorkTypePicker';

import type { LineChoices } from './unlistedBindingForm';

type Line = BindingReport['lines'][number];

export function UnlistedLineMapping({ line, position, scope, value, disabled, onChange }: {
  line: Line; position: number; scope: EntryCatalogScope; value?: LineChoices; disabled: boolean;
  onChange: (choices: LineChoices) => void;
}) {
  return <>
    {!line.workTypeId && <WorkTypePicker scope={scope} label={`Вид работы для строки ${position}`}
      value={value?.workType?.id ?? ''} type={value?.workType} disabled={disabled}
      onPick={workType => onChange({ ...value, workType })} />}
    {line.materials.map((material, index) => {
      if (material.nomenclatureId) return null;
      const picked = value?.materials?.[index];
      return <WorkCatalogPicker key={index} scope={scope} kind="materials" field
        label={`Номенклатура для материала ${index + 1}, строка ${position}`} title="Выберите номенклатуру"
        name={materialName} currentId={picked?.id} display={picked ? materialName(picked) : 'Выбрать номенклатуру'}
        disabled={disabled} onPick={item => onChange({ ...value, materials: { ...value?.materials, [index]: item } })} />;
    })}
  </>;
}
