import type { PositionProgressRow } from '@/shared/api/planningPositionProgress';
import { formatNumber, formatQuantityUnit } from '@/shared/format/format';
import { Button } from '@/shared/ui/Button';
import { StatusText } from '@/shared/ui/StatusText';

const stateText = {
  hidden: 'Факт скрыт правами',
  'not-connected': 'Учёт работ не подключён',
  partial: 'Факт неполный',
  review: 'Требуется сверка',
};

export function PositionProgressCell({ value, unit, panelId, open, onOpen, editable }: {
  value: PositionProgressRow;
  unit?: string;
  panelId: string;
  open: boolean;
  onOpen: () => void;
  editable: boolean;
}) {
  const quantity = (amount: number) => formatQuantityUnit(amount, unit, 4);
  return <div className="space-y-0.5">
    {value.actual !== null && value.plan !== null ? (
      <p className="tabular-nums text-body-medium">
        {formatNumber(value.actual, 4)} из {quantity(value.plan)}
        {value.percent === null ? '' : ` · ${formatNumber(value.percent, 1)}%`}
      </p>
    ) : <>
      {value.plan !== null && <p className="tabular-nums text-body-small">План {quantity(value.plan)}</p>}
      {value.actual !== null && <p className="tabular-nums text-body-medium">Факт {quantity(value.actual)}</p>}
    </>}
    {value.state !== 'ok' && <StatusText tone={value.state === 'partial' || value.state === 'review' ? 'warning' : 'quiet'}>
      {stateText[value.state]}
    </StatusText>}
    {value.facts.length > 0 && <Button id={`${panelId}-button`} variant="text"
      aria-controls={open ? panelId : undefined} aria-expanded={open} onClick={onOpen}>
      {open ? 'Свернуть разноску' : editable ? 'Разнести факт' : 'Посмотреть разноску'}
    </Button>}
  </div>;
}
