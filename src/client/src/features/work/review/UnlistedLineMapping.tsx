import { materialName, type EntryCatalogScope, type MaterialOption, type WorkTypeOption } from '@/shared/api/workEntryCatalog';
import type { BindingInput, BindingReport } from '@/shared/api/workUnlisted';
import { WorkCatalogPicker } from '@/shared/ui/WorkCatalogPicker';
import { WorkTypePicker } from '@/shared/ui/WorkTypePicker';

export interface LineChoices {
  workType?: WorkTypeOption;
  materials?: Record<number, MaterialOption>;
}

type Line = BindingReport['lines'][number];
type Choices = Record<string, LineChoices>;

export function hasUnmappedInputs(lines: Line[], choices: Choices) {
  return lines.some(line => (!line.workTypeId && !choices[line.id]?.workType)
    || line.materials.some((material, index) => !material.nomenclatureId && !choices[line.id]?.materials?.[index]));
}

export function bindingChoices(choices: Choices): Pick<BindingInput, 'workTypes' | 'materials'> {
  const entries = Object.entries(choices);
  return {
    workTypes: entries.flatMap(([lineId, choice]) => choice.workType ? [{ lineId, workTypeId: choice.workType.id }] : []),
    materials: entries.flatMap(([lineId, choice]) => Object.entries(choice.materials ?? {}).map(([index, material]) =>
      ({ lineId, materialIndex: Number(index), nomenclatureId: material.id }))),
  };
}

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
