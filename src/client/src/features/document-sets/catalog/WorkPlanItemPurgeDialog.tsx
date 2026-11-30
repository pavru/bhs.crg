import { useState } from 'react';
import { Banner } from '@/shared/ui/Banner';
import { Modal, ModalButtons, ModalExit, ModalPrimary } from '@/shared/ui/Modal';
import { TextField } from '@/shared/ui/TextField';
import { apiError } from '@/shared/utils/apiError';
import {
  matchesPlanItemCount, useWorkPlanItemPurge, workPlanItemPurgeOffered, type WorkPlanItemPurgeOffer,
} from '@/shared/api/workPlanItemPurge';

export function WorkPlanItemPurgeDialog({ id, name, initial, onClose }: {
  id: string;
  name: string;
  initial: WorkPlanItemPurgeOffer;
  onClose: () => void;
}) {
  const purge = useWorkPlanItemPurge();
  const [offer, setOffer] = useState(initial);
  const [input, setInput] = useState('');
  const [settled, setSettled] = useState(false);
  const [revision, setRevision] = useState('');
  const [refusal, setRefusal] = useState('');
  const matches = matchesPlanItemCount(input, offer.planItems);
  const invalid = settled && !!input && !matches;
  const done = purge.data;
  const hasResult = !!done || !!refusal;

  async function submit() {
    if (hasResult || purge.isPending) return;
    setSettled(true);
    if (!matches) return;
    try {
      await purge.mutateAsync({ id, planItems: offer.planItems });
    } catch (err) {
      const status = (err as { response?: { status?: number } })?.response?.status;
      const next = workPlanItemPurgeOffered(err);
      if (next) {
        setOffer(next);
        setInput('');
        setSettled(false);
        setRevision(apiError(err));
      } else {
        setRefusal(status === 403 ? 'Удаление позиций требует права core.catalog.purge. Обратитесь к администратору.'
          : status === 404 ? 'Запись справочника уже отсутствует.'
          : status === 409 ? apiError(err)
          : 'Не удалось получить результат удаления. Повторите обычное удаление записи, чтобы проверить, остались ли позиции.');
      }
    }
  }

  return <Modal open onOpenChange={open => { if (!open) onClose(); }}
    title={done ? 'Позиции перечня удалены' : refusal ? 'Проверка результата удаления' : 'Удалить позиции перечня работ?'}
    busy={purge.isPending} isDirty={!!input && !hasResult} acknowledge={hasResult ? 'Понятно' : undefined}
    footer={hasResult ? undefined : <ModalButtons><ModalExit>Отмена</ModalExit>
      <ModalPrimary danger loading={purge.isPending} disabled={!matches} onClick={() => void submit()}>
        Удалить позиции
      </ModalPrimary>
    </ModalButtons>}>
    {done ? <Banner tone="success">
      Удалено позиций: {done.planItems}. Потеряно ссылок: {done.references}.
      Теперь повторите обычное удаление записи «{name}».
    </Banner> : refusal ? <Banner tone="error">{refusal}</Banner> : <div className="space-y-4">
      <p className="text-body-medium">Чтобы удалить запись «{name}», сначала удалите её позиции перечня.</p>
      <dl className="grid grid-cols-[1fr_auto] gap-x-6 gap-y-2 text-body-medium">
        <dt>Позиций перечня</dt><dd className="m-0 text-right font-medium tabular-nums">{offer.planItems}</dd>
        <dt>Строек</dt><dd className="m-0 text-right tabular-nums">{offer.constructions}</dd>
        <dt>Теряемых ссылок</dt><dd className="m-0 text-right tabular-nums">{offer.references}</dd>
      </dl>
      {offer.holders.length > 0 && <ul className="space-y-1 text-body-small text-on-surface-variant">
        {offer.holders.map((holder, index) => <li key={index}>
          {holder.owner} · {holder.what}: {holder.rows}{holder.documents ? ` · ${holder.documents}` : ''}
        </li>)}
      </ul>}
      {offer.untraceable > 0 && <p className="text-body-small text-on-surface-variant">
        После удаления диагностика не покажет часть потерянных ссылок ({offer.untraceable}).
      </p>}
      {revision && <Banner tone="warning" urgent>{revision}</Banner>}
      <TextField label="Число позиций" type="text" inputMode="numeric" autoComplete="off"
        value={input} disabled={purge.isPending} hint="Введите число из строки «Позиций перечня»."
        error={invalid ? 'Число не совпадает с числом позиций перечня.' : undefined}
        onChange={event => { setInput(event.target.value); setSettled(false); }} onBlur={() => setSettled(true)}
        onKeyDown={event => { if (event.key === 'Enter' && !event.nativeEvent.isComposing) void submit(); }} />
    </div>}
  </Modal>;
}
