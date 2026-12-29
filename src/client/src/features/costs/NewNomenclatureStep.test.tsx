// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { apiClient } from '@/shared/api/client';
import type { IntakeKind } from '@/shared/api/nomenclatureIntake';
import { SnackbarProvider } from '@/shared/ui/SnackbarProvider';
import { NewNomenclatureStep } from './NewNomenclatureStep';
import type { LineWords } from './newNomenclature';

/**
 * Подсказка в шаге «Новая позиция» (issue #1533, ТЗ CORE-8, CORE-9): подсказывается ли поле, шаг знает
 * только из описания двери — кода `suggest` у поля; выбранное идёт тем же путём, что набор.
 */

vi.mock('@/shared/api/client', () => ({ apiClient: { get: vi.fn(), post: vi.fn() } }));

afterEach(() => { cleanup(); vi.resetAllMocks(); });

const KIND: IntakeKind = {
  typeId: 'kind-1', code: 'Кабель', name: 'Кабель', refusals: [],
  fields: [
    { key: 'Наименование', title: 'Наименование', required: true, identity: true, options: null, suggest: 'suggested' },
    { key: 'Производитель', title: 'Производитель', required: false, identity: true, options: null, suggest: 'suggested' },
    { key: 'Артикул', title: 'Артикул', required: false, identity: true, options: null, tag: 'nomenclature.article', suggest: 'article' },
  ],
};

function serve(kind = KIND) {
  vi.mocked(apiClient.get).mockImplementation(url => Promise.resolve({
    data: url === '/nomenclature/intake' ? { kinds: [kind] }
      : url === '/field-suggestions' ? { items: [{ value: 'Камкабель', here: true }] } : [],
  }));
  vi.mocked(apiClient.post).mockResolvedValue({ data: { exact: null, similar: [], more: false, unreadable: 0 } });
}
const suggestCalls = () => vi.mocked(apiClient.get).mock.calls.filter(([url]) => url === '/field-suggestions');
const similarCalls = () => vi.mocked(apiClient.post).mock.calls.filter(([url]) => url === '/nomenclature/similar');
const pause = (ms: number) => act(() => new Promise(r => setTimeout(r, ms)));

function step(from: LineWords = { name: 'ВВГнг 3х2,5' }) {
  return render(
    <QueryClientProvider client={new QueryClient()}>
      <SnackbarProvider>
        <NewNomenclatureStep from={from} plate={null} narrow onBack={() => {}} onPick={() => {}} />
      </SnackbarProvider>
    </QueryClientProvider>,
  );
}

it('сохраняет код из счёта в прежний артикул без сопоставленного тега', async () => {
  const article = KIND.fields[2];
  serve({
    ...KIND, mapped: [],
    fields: [
      KIND.fields[0],
      { ...article, key: 'КодПоставщика', title: 'Артикул поставщика', tag: null },
      { ...article, identity: false, required: true, tag: null },
    ],
  });
  vi.mocked(apiClient.post).mockImplementation(url => Promise.resolve({
    data: url === '/nomenclature' ? { id: 'card-1', name: 'Коробка' }
      : { exact: null, similar: [], more: false, unreadable: 0 },
  }));
  step({ name: 'Коробка', code: 'BOX-2S3' });

  const supplier = await screen.findByRole<HTMLInputElement>('textbox', { name: 'Артикул поставщика' });
  const canonical = screen.getByRole<HTMLInputElement>('textbox', { name: 'Артикул' });
  expect(supplier.value).toBe('BOX-2S3');
  expect(canonical.value).toBe('');
  fireEvent.change(canonical, { target: { value: 'LOCAL-17' } });
  const save = await screen.findByRole<HTMLButtonElement>('button', { name: 'Завести позицию' });
  await waitFor(() => expect(save.disabled).toBe(false));
  fireEvent.click(save);

  await waitFor(() => expect(apiClient.post).toHaveBeenCalledWith('/nomenclature', {
    typeId: KIND.typeId, values: { Наименование: 'Коробка', КодПоставщика: 'BOX-2S3', Артикул: 'LOCAL-17' }, refs: {},
  }));
});

describe('шаг «Новая позиция»: подсказка по введённому ранее', () => {
  it('производитель — из справочника уровня «вся система»; подстановка запускает поиск похожих', async () => {
    serve();
    step();
    const maker = await screen.findByRole('combobox', { name: 'Производитель' }) as HTMLInputElement;
    maker.focus();
    fireEvent.change(maker, { target: { value: 'Кам' } });
    await waitFor(() => expect(suggestCalls()).toHaveLength(1));
    expect(suggestCalls()[0][1]?.params).toMatchObject({ type: 'kind-1', field: 'Производитель', q: 'Кам', scope: 'System' });

    await waitFor(() => expect(maker.getAttribute('aria-expanded')).toBe('true'));
    fireEvent.keyDown(maker, { key: 'ArrowDown' });
    fireEvent.keyDown(maker, { key: 'Enter' });
    expect(maker.value).toBe('Камкабель');

    // Похожие спрашиваются о подставленном, как о набранном: производитель — поле ключа.
    await waitFor(() => expect(similarCalls().some(([, body]) =>
      (body as { values: Record<string, string> }).values['Производитель'] === 'Камкабель')).toBe(true));
  });

  it('однозначное поле (артикул) адрес не зовёт', async () => {
    serve();
    step();
    const article = await screen.findByRole('textbox', { name: 'Артикул' });
    fireEvent.change(article, { target: { value: 'S201' } });
    await pause(300);
    expect(suggestCalls()).toHaveLength(0);
  });
});
