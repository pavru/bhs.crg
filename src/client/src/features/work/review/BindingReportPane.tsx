import { formatCount, formatNumber } from '@/shared/format/format';
import type { BindingLabels, BindingReport } from '@/shared/api/workUnlisted';
import type { ReactNode } from 'react';

import { bindingHours } from './unlistedBindingForm';

export function BindingReportPane({ title, report, labels, lineAction }: {
  title: string;
  report: BindingReport;
  labels: BindingLabels;
  lineAction?: (line: BindingReport['lines'][number], index: number) => ReactNode;
}) {
  return <section className="min-w-0 space-y-2 rounded-md bg-surface-container-low p-4">
    <h3 className="text-title-medium break-words">{title} · {bindingHours(report.hours)}</h3>
    {report.note && <p className="whitespace-pre-wrap break-words text-body-medium">{report.note}</p>}
    <ul className="divide-y divide-outline-variant">
      {report.lines.map((line, index) => {
        const name = line.customName || (line.workTypeId && labels.workTypes[line.workTypeId]) || 'Вид работы недоступен';
        const variant = line.variantId && labels.workVariants[line.variantId];
        return <li key={line.id} className="space-y-1 break-words py-2 text-body-medium">
          <p>{name}{variant && ` · ${variant}`}</p>
          <p className="text-on-surface-variant">{formatNumber(line.volume, 4)} {labels.units[line.unitId]}
            {line.photos.length > 0 && ` · Фото ${formatCount(line.photos.length)}`}</p>
          {line.location && <p>{line.location}</p>}
          {line.comment && <p className="whitespace-pre-wrap">{line.comment}</p>}
          {line.materials.map(({ nomenclatureId, note }, index) => <p key={index}>
            {[nomenclatureId && (labels.materials?.[nomenclatureId] || 'Позиция номенклатуры недоступна'), note].filter(Boolean).join(' · ')}
          </p>)}
          {lineAction?.(line, index)}
        </li>;
      })}
    </ul>
  </section>;
}
