import type { ReportInput, WorkReport } from '@/shared/api/workReports';
import { formatInput } from '@/shared/format/format';

export type FactFields = { volume?: string; hours?: string; location?: string; variantId?: string; materialId?: string };

type FactReport = Pick<ReportInput, 'hours' | 'lines'> | Pick<WorkReport, 'hours' | 'lines'>;

function factValues(report: FactReport, line?: FactReport['lines'][number]) {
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
  const before = factValues(first, first.lines.find(line => line.id === lineId));
  const local = factValues(requested, requested.lines.find(line => line.id === lineId));
  const assignmentId = before.line?.dailyAssignmentId;
  const linked = assignmentId ? written.lines.find(line => line.dailyAssignmentId === assignmentId) : undefined;
  const current = factValues(written, linked);
  const fields: FactFields = {};
  const conflicts: string[] = linked ? [] : ['связь строки с заданием'];

  for (const key of ['volume', 'hours', 'location', 'variantId'] as const) {
    // Без сохранённой строки задания для нового переноса понадобятся все введённые реквизиты.
    if (!linked && key !== 'hours') {
      if (local.fields[key]) fields[key] = local.fields[key];
      continue;
    }
    if (local.fields[key] === before.fields[key] || local.fields[key] === current.fields[key]) continue;
    fields[key] = local.fields[key];
    if (current.fields[key] !== before.fields[key]) {
      conflicts.push(key === 'variantId' ? labels[key] : `${labels[key]} (в отчёте: ${current.fields[key] || 'не указано'})`);
    }
  }

  const addedMaterial = local.line?.materials.find(item => !linked
    || (!before.line?.materials.some(old => old.nomenclatureId === item.nomenclatureId)
      && !linked.materials.some(saved => saved.nomenclatureId === item.nomenclatureId)));
  if (addedMaterial) fields.materialId = addedMaterial.nomenclatureId;
  return { fields, conflicts };
}
