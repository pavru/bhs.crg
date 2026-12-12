import type { ReportInput, WorkReport } from '@/shared/api/workReports';
import { formatInput } from '@/shared/format/format';

export type FactFields = { volume?: string; hours?: string; location?: string; variantId?: string; materialId?: string };

type FactReport = Pick<ReportInput, 'hours' | 'lines'> | Pick<WorkReport, 'hours' | 'lines'>;

function factValues(report: FactReport, lineId: string) {
  const line = report.lines.find(item => item.id === lineId);
  return {
    line,
    fields: {
      volume: formatInput(line?.volume), hours: formatInput(report.hours),
      location: line?.location ?? '', variantId: line?.variantId ?? '',
    },
  };
}

const labels = { volume: 'Объём', hours: 'Часы за смену', location: 'Место', variantId: 'Вариант вида работы' };

export function rebaseAssignmentCreation(first: ReportInput, requested: ReportInput, written: WorkReport, lineId: string) {
  const before = factValues(first, lineId);
  const local = factValues(requested, lineId);
  const current = factValues(written, lineId);
  const fields: FactFields = {};
  const conflicts: string[] = [];

  for (const key of ['volume', 'hours', 'location', 'variantId'] as const) {
    if (local.fields[key] === before.fields[key] || local.fields[key] === current.fields[key]) continue;
    fields[key] = local.fields[key];
    if (current.fields[key] !== before.fields[key]) {
      conflicts.push(key === 'variantId' ? labels[key] : `${labels[key]} (в отчёте: ${current.fields[key] || 'не указано'})`);
    }
  }

  const addedMaterial = local.line?.materials.find(item => !before.line?.materials.some(old => old.nomenclatureId === item.nomenclatureId)
    && !current.line?.materials.some(saved => saved.nomenclatureId === item.nomenclatureId));
  if (addedMaterial) fields.materialId = addedMaterial.nomenclatureId;

  if (Object.keys(fields).length && (!current.line || current.line.dailyAssignmentId !== before.line?.dailyAssignmentId)) {
    conflicts.push('связь строки с заданием');
  }
  return { fields, conflicts };
}
