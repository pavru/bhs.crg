import { useEffect, useState, type ReactNode } from 'react';
import { Button } from '../../src/shared/ui/Button';
import { Card } from '../../src/shared/ui/Card';
import { RadioGroup } from '../../src/shared/ui/RadioGroup';
import { StatusText } from '../../src/shared/ui/StatusText';

const key = 'bhs.design.unf02.c.v1';
const initial = {
  bulk: false, pack: '', kit: false, corrected: false, certificate: false,
  changed: false, discovered: false, archivePack: '', coil: false, applied: false,
};
type Draft = typeof initial;
type Panel = 'ready' | 'loading' | 'error' | 'empty';

function loadDraft(): Draft {
  try {
    return { ...initial, ...JSON.parse(sessionStorage.getItem(key) || '{}') };
  } catch {
    return { ...initial };
  }
}

function Details({ label, children }: { label: string; children: ReactNode }) {
  return <details className="min-w-0">
    <summary className="cursor-pointer rounded-xs py-2 text-label-large text-primary focus-ring">{label}</summary>
    <div className="grid gap-3 pt-2">{children}</div>
  </details>;
}

const packs = [
  { value: 'small', label: 'Упаковка по 10 штук' },
  { value: 'large', label: 'Упаковка по 50 штук' },
];

export default function VariantC() {
  const [draft, setDraft] = useState(loadDraft);
  const [panel, setPanel] = useState<Panel>('ready');
  const [message, setMessage] = useState('');
  const [operation, setOperation] = useState<'inventory' | 'apply'>('inventory');
  const patch = (change: Partial<Draft>) => setDraft(previous => ({ ...previous, ...change }));
  useEffect(() => {
    sessionStorage.setItem(key, JSON.stringify(draft));
  }, [draft]);

  useEffect(() => {
    if (panel !== 'loading') return;
    const timer = window.setTimeout(() => {
      if (operation === 'apply') {
        if (draft.changed && !draft.discovered) {
          setDraft(previous => ({ ...previous, discovered: true }));
          setMessage('Сверка нашла две строки для разбора. Остальные решения сохранены.');
        } else {
          setDraft(previous => ({ ...previous, applied: true }));
          setMessage('Семейство переведено целиком. Результат записан в журнал макета.');
        }
      }
      setPanel('ready');
    }, 850);
    return () => window.clearTimeout(timer);
  }, [panel, operation, draft.changed, draft.discovered]);

  const check = (next: typeof operation) => { setOperation(next); setPanel('loading'); };
  const ready = draft.bulk && draft.pack && draft.kit && draft.certificate &&
    (!draft.discovered || (draft.archivePack && draft.coil));
  const count = draft.discovered ? 7 : 6;
  const bulkCount = draft.discovered ? 3 : 4;
  return <div className="mx-auto grid w-full max-w-5xl min-w-0 gap-4 text-body-medium text-on-surface">
    <div role="status" aria-live="polite">{panel === 'loading' ? 'Проверяем состав семейства и связи сертификатов…' : message}</div>
    {panel === 'error' && <Card invalid title="Не удалось проверить семейство">
      <p role="alert">Сервис проверки схем не ответил вовремя. Решения сохранены в этой вкладке.</p>
      <div><Button variant="tonal" onClick={() => check('inventory')}>Повторить проверку</Button></div>
    </Card>}
    {panel === 'empty' && <Card title="Карточек для перехода нет">
      <p>Проверены действующие и архивные записи. Семейство уже использует ссылки на единицы.</p>
    </Card>}
    {panel === 'ready' && !draft.applied && <>
      <Card variant="filled" title="Семейство «Номенклатура»">
        <p className="text-headline-small text-on-surface">{count} карточек · 2 типа</p>
        <p>Переход с текстовых единиц на общий справочник. До подтверждения действует прежняя схема.</p>
        <Details label="Состав проверки">
          <p>«Номенклатура» — 3 карточки. Подтип «Кабель» — {count - 3}, включая 1 архивную. Учтены общие и локальные связи сертификатов.</p>
          <p>Н-01 и К-01 — «шт.». Н-02 — «шт». Н-03 — «компл.». К-02 — «уп.». К-03 (архив) — {draft.discovered ? '«уп.»' : '«шт.»'}.{draft.discovered && ' К-04 — «бухта».'}</p>
        </Details>
      </Card>
      <Card invalid={!draft.certificate} title={draft.certificate ? 'Ключи материалов различаются' : 'Два сертификата на один будущий ключ'}>
        <div><StatusText tone={draft.certificate ? 'success' : 'error'}>{draft.certificate ? 'Подбор проверен' : 'Блокирует переход'}</StatusText></div>
        <p>{draft.certificate
          ? 'После уточнения марки для каждого материала подбирается прежний сертификат. Н-01 → С-14, Н-02 → С-28.'
          : 'В области «Участок Север» после замены единицы две карточки будут иметь один ключ материала. Для каждой требуется свой сертификат.'}</p>
        <Details label="Сверить исходные карточки">
          <p>Н-01 · Муфта М4 · «шт.» · сертификат С-14. Н-02 · Муфта {draft.corrected ? 'М4-Л' : 'М4'} · «шт» · сертификат С-28. Обе записи единицы ведут к «Штука».</p>
          <p>В исходном паспорте Н-02 указано исполнение М4-Л. После уточнения марки ключи различаются, оба сертификата остаются привязаны к своим материалам.</p>
          <div className="flex flex-wrap gap-2">
            <Button multiline variant="outlined" disabled={draft.corrected} onClick={() => patch({ corrected: true })}>{draft.corrected ? 'Марка уточнена в источнике' : 'Уточнить марку Н-02 по паспорту'}</Button>
            <Button multiline variant="tonal" disabled={draft.certificate} onClick={() => {
              if (draft.corrected) patch({ certificate: true });
              setMessage(draft.corrected ? 'Повторный подбор подтвердил обе прежние связи.' : 'Коллизия сохраняется. Сверьте марку Н-02 с паспортом.');
            }}>Проверить подбор</Button>
          </div>
        </Details>
      </Card>
      <div className="grid min-w-0 gap-4 md:grid-cols-2">
        <Card title="Единицы для разбора">
          <RadioGroup label="К-02 · «уп.» — выберите единицу" items={packs} value={draft.pack || undefined} onChange={pack => patch({ pack })} />
          <p>Н-03 · «компл.» — единицы «Комплект» в справочнике нет.</p>
          <div><Button variant="outlined" multiline disabled={draft.kit} onClick={() => patch({ kit: true })}>{draft.kit ? 'Создание комплекта согласовано' : 'Согласовать создание комплекта'}</Button></div>
        </Card>
        <Card title="Однозначные соответствия">
          <p className="text-title-large text-on-surface">«шт.», «шт» → Штука</p>
          <p>{bulkCount} карточки используют одну единицу. Решение применяется ко всей группе.</p>
          <div><Button variant="tonal" multiline disabled={draft.bulk} onClick={() => patch({ bulk: true })}>{draft.bulk ? 'Группа подтверждена' : 'Подтвердить группу'}</Button></div>
        </Card>
      </div>
      {draft.discovered && <Card title="Изменения после инвентаризации">
        <RadioGroup label="К-03 · архив · «шт.» заменили на «уп.»" items={packs} value={draft.archivePack || undefined} onChange={archivePack => patch({ archivePack })} />
        <p>Новая карточка К-04 подтипа «Кабель» использует отсутствующую единицу «бухта».</p>
        <div><Button variant="outlined" multiline disabled={draft.coil} onClick={() => patch({ coil: true })}>{draft.coil ? 'Создание бухты согласовано' : 'Согласовать создание бухты'}</Button></div>
      </Card>}
      <Card title="Подтверждение семейства">
        <p>Перед записью повторно проверим схемы, карточки и связи. Переход применится одной операцией.</p>
        <div><Button multiline variant="filled" disabled={!ready} title={!ready ? 'Разберите все единицы и проверьте подбор сертификатов' : undefined} onClick={() => check('apply')}>Проверить и применить переход</Button></div>
      </Card>
    </>}
    {panel === 'ready' && draft.applied && <Card title="Переход завершён"><p>Переведено карточек — {count}. Сохранены обе связи сертификатов. Запись журнала доступна в этой вкладке.</p></Card>}
    <Details label="Состояния макета">
      <div className="flex flex-wrap gap-2">
        <Button onClick={() => { setMessage(''); check('inventory'); }}>Загрузка</Button>
        <Button onClick={() => { setMessage(''); setPanel('error'); }}>Ошибка</Button>
        <Button onClick={() => { setMessage(''); setPanel('empty'); }}>Пустая база</Button>
        <Button onClick={() => { setMessage(''); setPanel('ready'); }}>К сводке</Button>
        <Button multiline disabled={draft.changed || draft.applied} onClick={() => { patch({ changed: true }); setMessage('В источнике изменена архивная карточка и добавлена новая. Изменения обнаружит сверка перед применением.'); }}>Изменить источник до сверки</Button>
        <Button onClick={() => { setDraft({ ...initial }); setPanel('ready'); setMessage('Начата новая проверка.'); }}>Начать заново</Button>
      </div>
    </Details>
  </div>;
}
