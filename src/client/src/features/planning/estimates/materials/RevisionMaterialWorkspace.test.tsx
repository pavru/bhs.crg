// @vitest-environment jsdom
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { apiClient } from '@/shared/api/client';
import type { MaterialGroup, MaterialOccurrence, MaterialOccurrences, MaterialTarget } from '@/shared/api/planningMatches';
import { REVISION } from '../matchFixtures';
import { RevisionMaterialWorkspace } from './RevisionMaterialWorkspace';

vi.mock('@/shared/api/client', () => ({ apiClient: { get: vi.fn(), put: vi.fn() } }));
let write = true;
vi.mock('@/shared/api/access', () => ({ useCan: () => ({ permission: (code: string) => write && code === 'plan.estimate.edit' }) }));
vi.mock('@/shared/ui/Snackbar', () => ({ useSnackbar: () => ({ success: vi.fn() }) }));
vi.mock('@/shared/hooks/useMedia', async importOriginal => ({
  ...await importOriginal<typeof import('@/shared/hooks/useMedia')>(), useMedia: () => true,
}));

const invoice = 'Счёт-фактура №68 от 21.08.2026';
const group: MaterialGroup = {
  key: 'group', sourceName: 'Кабель', sourceCode: 'ФСБЦ-1', sourceCodes: ['ФСБЦ-1'], sourceUnit: 'м',
  justifications: ['ФСБЦ-1', invoice],
  resourceId: 'embedded', canRemember: true, rows: 2, unmatchedRows: 0, quantity: 5, nomenclatureId: null,
  standaloneOccurrences: 1, embeddedOccurrences: 1, unmatchedOccurrences: 0, marks: [{ code: 'mixed', text: 'Разные цели' }],
};
const first: MaterialTarget = { id: 'm1', name: 'Старая карточка А', archived: false, missing: false };
const second: MaterialTarget = { id: 'm2', name: 'Старая карточка Б', archived: false, missing: false };
const third: MaterialTarget = { id: 'm3', name: 'Действующая карточка', archived: false, missing: false };
const base = {
  rowOrder: 30, rowName: 'Прокладка кабеля', rowNumber: '30', section: { code: '1', name: 'Монтаж' },
  name: 'Кабель', code: 'ФСБЦ-1', justification: 'ФСБЦ-1', unit: 'м', quantity: 2, target: first,
};
const embedded: MaterialOccurrence = { ...base, id: 'embedded', rowId: 'row1', source: 'embedded' };
const standalone: MaterialOccurrence = {
  ...base, id: 'standalone', rowId: 'row2', rowNumber: '31', rowName: 'Поставка кабеля',
  source: 'standalone', code: null, justification: invoice, quantity: 3, target: second,
};
const page: MaterialOccurrences = {
  items: [embedded, standalone], total: 2, groupTotal: 2, nextOffset: null,
  targets: [{ target: first, count: 1 }, { target: second, count: 1 }],
  version: '17', frozen: false, hidden: [{ code: 'cost', permission: 'plan.estimate.cost', name: 'Сметные цены' }],
};

const prefix = '/plan/revisions/rev3';
let frozen = false;
let reload = false;
let groupReply = group;
let occurrencesReply = page;

beforeEach(() => {
  Element.prototype.hasPointerCapture ??= () => false;
  Element.prototype.releasePointerCapture ??= () => {};
  Element.prototype.scrollIntoView ??= () => {};
  write = true;
  frozen = false;
  reload = false;
  groupReply = group;
  occurrencesReply = page;
  vi.mocked(apiClient.get).mockImplementation(async (url, config) => {
    if (url === `${prefix}/materials`) return { data: { items: [groupReply] } } as never;
    if (url === `${prefix}/materials/occurrences`) {
      const items = occurrencesReply.items.filter(item => !config?.params?.source || item.source === config.params.source);
      return { data: { ...occurrencesReply, items, total: items.length, frozen, version: reload ? '18' : '17' } } as never;
    }
    if (url.endsWith('/candidates') || url === '/plan/nomenclature') return { data: {
      items: [{ id: third.id, name: third.name, type: 'Материал', matchedAlias: null, why: [], strong: false }],
      more: false, inArchive: 0, unreadable: 0, recalledUnusable: null,
    } } as never;
    throw new Error(`неожиданный адрес ${url}`);
  });
  vi.mocked(apiClient.put).mockResolvedValue({
    data: { matched: 2, version: '18', memory: { remembered: 0, replaced: 0, failed: false } },
  } as never);
});
afterEach(() => { cleanup(); vi.clearAllMocks(); });

function mount() {
  const onRow = vi.fn();
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(<QueryClientProvider client={client}>
    <RevisionMaterialWorkspace revision={REVISION} onClose={vi.fn()} onRow={onRow} />
  </QueryClientProvider>);
  return onRow;
}

async function startChoice(edit: string | RegExp) {
  fireEvent.click(await screen.findByRole('button', { name: edit }));
  fireEvent.change(await screen.findByRole('combobox', { name: 'Поиск по номенклатуре' }), { target: { value: 'карточка' } });
  fireEvent.click(await screen.findByRole('option', { name: third.name! }));
  fireEvent.click(screen.getByRole('button', { name: 'Проверить изменения' }));
}

it('показывает обоснование самостоятельной позиции и находит по номеру документа', async () => {
  mount();
  const search = await screen.findByPlaceholderText('Материал или обоснование');
  fireEvent.change(search, { target: { value: 'Счёт-фактура №9' } });
  expect(await screen.findByText('По этому отбору материалов нет')).toBeTruthy();
  fireEvent.change(search, { target: { value: '№68' } });
  const detail = await screen.findByRole('region', { name: 'Вхождения материала' });
  expect(await within(detail).findByText(invoice)).toBeTruthy();
});

it('видит один материал и в частично сопоставленных, и в конфликтных группах', async () => {
  groupReply = { ...group, rows: 3, embeddedOccurrences: 2, unmatchedOccurrences: 1, unmatchedRows: 1 };
  occurrencesReply = { ...page,
    items: [...page.items, { ...embedded, id: 'unmatched', rowId: 'row3', rowNumber: '32', target: null }],
    groupTotal: 3, total: 3, targets: [...page.targets, { target: null, count: 1 }],
  };
  mount();
  const filter = await screen.findByRole('combobox', { name: 'Состояние привязки' });
  const list = await screen.findByRole('navigation', { name: 'Группы материалов' });
  for (const option of ['Частично сопоставлено', 'Конфликт']) {
    fireEvent.keyDown(filter, { key: 'Enter' });
    fireEvent.click(await screen.findByRole('option', { name: option }));
    expect(await within(list).findByText('Кабель')).toBeTruthy();
    expect(within(list).getByText('Без привязки: 1')).toBeTruthy();
  }
  fireEvent.keyDown(filter, { key: 'Enter' });
  fireEvent.click(await screen.findByRole('option', { name: 'Сопоставлено' }));
  expect(await within(list).findByText('По этому отбору материалов нет')).toBeTruthy();
});

it('фильтрует встроенные ресурсы, исправляет полный конфликт с подтверждением всей группы', async () => {
  mount();
  const source = await screen.findByRole('combobox', { name: 'Источник' });
  fireEvent.keyDown(source, { key: 'Enter' });
  fireEvent.click(await screen.findByRole('option', { name: 'Ресурс расценки' }));
  await waitFor(() => expect(apiClient.get).toHaveBeenCalledWith(`${prefix}/materials/occurrences`,
    expect.objectContaining({ params: expect.objectContaining({ key: 'group', source: 'embedded' }) })));
  const visible = await screen.findByRole('region', { name: 'Вхождения материала' });
  await within(visible).findByText(/1 из 2 вх\./);
  expect(within(visible).queryByText(second.name!)).toBeNull();
  expect(within(visible).queryByRole('columnheader', { name: 'Цена' })).toBeNull();
  expect(within(visible).getByText('Конфликт')).toBeTruthy();

  await startChoice('Изменить группу');
  const dialog = await screen.findByRole('dialog', { name: 'Подтвердить привязку материала' });
  expect(within(dialog).getByText('Вся группа, включая вхождения вне текущего фильтра')).toBeTruthy();
  expect(within(dialog).getByText(/В охвате 2 вх.*к замене: 2/)).toBeTruthy();
  const preview = await within(dialog).findByRole('region', { name: 'Вхождения перед изменением' });
  expect(within(preview).getByText(second.name!)).toBeTruthy();
  expect(apiClient.put).not.toHaveBeenCalled();
  const remember = within(dialog).getByRole('checkbox', { name: /Запомнить эту карточку/ }) as HTMLInputElement;
  expect(remember.checked).toBe(false);
  fireEvent.click(remember);
  fireEvent.click(within(dialog).getByRole('button', { name: 'Применить' }));
  await waitFor(() => expect(apiClient.put).toHaveBeenCalledWith(`${prefix}/materials/match`, {
    key: 'group', nomenclatureId: 'm3', onlyUnmatched: false, remember: true,
  }, { headers: { 'If-Match': '17' } }));
});

it('точечно перепривязывает встроенный ресурс без изменения памяти', async () => {
  mount();
  await startChoice('Изменить вхождение в строке № 30');
  const dialog = await screen.findByRole('dialog', { name: 'Подтвердить привязку материала' });
  expect(within(dialog).getByText('Только вхождение в строке № 30')).toBeTruthy();
  expect(within(dialog).getByText(/В охвате 1 вх.*к замене: 1/)).toBeTruthy();
  fireEvent.click(within(dialog).getByRole('button', { name: 'Применить' }));
  await waitFor(() => expect(apiClient.put).toHaveBeenCalledWith(`${prefix}/resources/embedded/match`,
    { nomenclatureId: 'm3', remember: false }, { headers: { 'If-Match': '17' } }));
});

it('версия изменилась во время предпросмотра, отправка невозможна', async () => {
  mount();
  fireEvent.click(await screen.findByRole('button', { name: 'Изменить группу' }));
  const search = await screen.findByRole('combobox', { name: 'Поиск по номенклатуре' });
  fireEvent.change(search, { target: { value: 'карточка' } });
  await screen.findByRole('option', { name: third.name! });
  fireEvent.keyDown(search, { key: 'ArrowDown' });
  fireEvent.keyDown(search, { key: 'Enter' });
  reload = true;
  fireEvent.click(screen.getByRole('button', { name: 'Проверить изменения' }));
  expect(await screen.findByText(/Редакция изменилась после просмотра/)).toBeTruthy();
  expect((screen.getByRole('button', { name: 'Применить' }) as HTMLButtonElement).disabled).toBe(true);
  expect(apiClient.put).not.toHaveBeenCalled();
});

it('для фиксации сохраняет просмотр и переход к исходной строке', async () => {
  frozen = true;
  const onRow = mount();
  const row = await screen.findByRole('button', { name: 'Перейти к строке ЛСР № 30' });
  expect(screen.queryByRole('button', { name: 'Изменить группу' })).toBeNull();
  expect(screen.queryByRole('button', { name: 'Изменить вхождение в строке № 30' })).toBeNull();
  fireEvent.click(row);
  expect(onRow).toHaveBeenCalledWith(embedded);
});
