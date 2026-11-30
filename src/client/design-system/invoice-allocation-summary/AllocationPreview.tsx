import { useId, useState } from 'react';
import { Card } from '@/shared/ui/Card';
import { Icon } from '@/shared/ui/Icon';
import { CheckCircle, KeyboardArrowDown, KeyboardArrowUp } from '@/shared/ui/icons';
import { InvoicePart } from '@/features/costs/InvoicePart';
import { scenarios, type ScenarioKey, type Variant } from './scenarios';

function Status({ children }: { children: string }) {
  return <span className="allocation-status"><Icon icon={CheckCircle} size={18} filled aria-hidden />{children}</span>;
}

function TargetGroup({ label, names, asList }: { label: string; names: string[]; asList: boolean }) {
  if (!names.length) return null;
  return <div className="allocation-names-group">
    <p className="text-label-large text-on-surface-variant">{label}</p>
    {asList
      ? <ul className="allocation-names-grid" role="list">{names.map(name => <li key={name}>{name}</li>)}</ul>
      : <p>{names.join(' · ')}</p>}
  </div>;
}

function AllocationCard({ variant, scenario }: { variant: Variant; scenario: ScenarioKey }) {
  const { sites, articles, details } = scenarios[scenario];
  const [open, setOpen] = useState(false);
  const summaryId = useId();
  const bodyId = useId();
  const headerClass = `allocation-part-head state-layer state-layer-row ${open ? 'rounded-t-md' : 'rounded-md'}`;
  return <Card variant="outlined" flush className="overflow-visible!">
    <section className="allocation-part" aria-label="Разноска">
      <div className={headerClass} data-variant={variant}>
        <h3 aria-label="Разноска" className="allocation-part-label">
          <button type="button" data-li-target="" className="allocation-part-toggle"
            aria-label={`${open ? 'Свернуть' : 'Развернуть'} «Разноска»`} aria-expanded={open}
            aria-controls={bodyId} aria-describedby={open ? undefined : summaryId} onClick={() => setOpen(!open)}>
            <span aria-hidden className="text-on-surface-variant tabular-nums">3</span> Разноска
          </button>
        </h3>
        <span className="allocation-part-chevron text-on-surface-variant">
          <Icon icon={open ? KeyboardArrowUp : KeyboardArrowDown} size={24} aria-hidden />
        </span>
        {!open && (variant === 'a'
          ? <p id={summaryId} className="allocation-part-summary allocation-inline text-body-medium">
              <span className="text-on-surface-variant">Разноска сходится</span>
              {sites.length > 0 && <> — {sites.join(' · ')}</>}
              {articles.length > 0 && <> · <span className="text-on-surface-variant">Вне строек</span> — {articles.join(' · ')}</>}
            </p>
          : <div id={summaryId} className="allocation-part-summary text-body-medium">
              <p className="text-on-surface-variant">Разноска сходится</p>
              <div className="allocation-grouped">
                <TargetGroup label="Стройки" names={sites} asList={variant === 'c'} />
                <TargetGroup label="Вне строек" names={articles} asList={variant === 'c'} />
              </div>
            </div>)}
      </div>
      <div id={bodyId} hidden={!open} className="allocation-part-body text-body-medium">
        <p className="text-label-large text-on-surface-variant">Объекты и разделы</p>
        <ul className="allocation-detail-list" role="list">{details.map(name => <li key={name}>{name}</li>)}</ul>
      </div>
    </section>
  </Card>;
}

function ContextPart({ step, title, line, details }: { step?: number; title: string; line: string; details: string }) {
  const [open, setOpen] = useState(false);
  return <InvoicePart step={step} title={title} line={line} open={open} onToggle={() => setOpen(!open)}>
    <p className="text-body-medium">{details}</p>
  </InvoicePart>;
}

export function InvoicePreview({ variant, scenario, compact = false }: {
  variant: Variant; scenario: ScenarioKey; compact?: boolean;
}) {
  const { lineCount } = scenarios[scenario];
  return <div className="allocation-invoice">
    <header className="allocation-invoice-heading">
      <div className="flex flex-wrap items-center gap-x-3 gap-y-1">
        <strong className="text-title-medium">Счёт №104</strong>
        <Status>Разобран</Status><Status>Оплачен</Status>
      </div>
      <p className="text-body-medium text-on-surface-variant">Электрокомплект · 19.11.2026 · 16&nbsp;129,80 ₽</p>
    </header>
    <div className="allocation-form">
      {!compact && <>
        <ContextPart title="Кто и сколько" step={1} line="Электрокомплект → Монтажстрой · к оплате 16 129,80 ₽"
          details="Поставщик — Электрокомплект. Плательщик — Монтажстрой. К оплате 16 129,80 ₽." />
        <ContextPart title="Строки" step={2} line={lineCount ? `строк: ${lineCount}` : 'строк нет'}
          details={lineCount ? `В счёте ${lineCount} строк.` : 'Сумма разнесена целиком.'} />
      </>}
      <AllocationCard variant={variant} scenario={scenario} />
      {!compact && <>
        <ContextPart title="Сроки и оплата" step={4} line="срок не определён · оплачен 25.11.2026"
          details="Оплата внесена 25.11.2026. Срок оплаты не определён." />
        <ContextPart title="Ещё" line="основание, назначение, дополнительные поля" details="Оплата материалов для монтажа." />
      </>}
    </div>
  </div>;
}
