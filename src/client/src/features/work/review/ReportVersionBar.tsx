import type { ReviewReportVersion } from '@/shared/api/workReview';
import { formatDateTime } from '@/shared/format/format';
import { Select, SelectItem } from '@/shared/ui/Select';

export function ReportVersionBar({ currentVersion, versions, viewedVersion, atClosingVersion, onChange }: {
  currentVersion: number; versions: ReviewReportVersion[]; viewedVersion: number; atClosingVersion: number | null;
  onChange: (number: number | undefined) => void;
}) {
  if (!versions.length) return null;
  const shown = versions.find(version => version.number === viewedVersion);
  return <div className="flex flex-wrap items-center gap-x-5 gap-y-2">
    <div className="w-64 max-w-full">
      <Select label="Версия отчёта" density="dense" value={String(viewedVersion)}
        onValueChange={value => onChange(Number(value) === currentVersion ? undefined : Number(value))}>
        <SelectItem value={String(currentVersion)}>Версия {currentVersion} · действующая</SelectItem>
        {[...versions].reverse().map(version => <SelectItem key={version.number} value={String(version.number)}>
          Версия {version.number}{version.number === atClosingVersion ? ' · на момент закрытия' : ''}
        </SelectItem>)}
      </Select>
    </div>
    {shown && <div className="text-body-small text-on-surface-variant">
      <p>Заменил {shown.author.name} · {formatDateTime(shown.at)}</p>
      <p className="whitespace-pre-wrap">Причина исправления · {shown.reason}</p>
    </div>}
  </div>;
}
