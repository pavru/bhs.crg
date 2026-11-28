import type { MaterialOption, WorkTypeOption } from '@/shared/api/workEntryCatalog';
import type { BindingInput, BindingReport } from '@/shared/api/workUnlisted';
import { formatNumber } from '@/shared/format/format';

export interface LineChoices {
  workType?: WorkTypeOption;
  materials?: Record<number, MaterialOption>;
}

type Choices = Record<string, LineChoices>;

export function bindingHours(hours: number | null) {
  return hours === null ? 'часы не указаны' : `${formatNumber(hours)} ч`;
}

export function hasUnmappedInputs(lines: BindingReport['lines'], choices: Choices) {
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
