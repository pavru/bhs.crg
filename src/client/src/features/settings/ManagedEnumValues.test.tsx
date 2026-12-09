// @vitest-environment jsdom
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router';
import { afterEach, expect, it, vi } from 'vitest';
import { apiClient } from '@/shared/api/client';
import type { EnumTypeDef } from '@/shared/api/enumTypes';
import { ManagedEnumValues } from './ManagedEnumValues';

vi.mock('@/shared/api/client', () => ({ apiClient: { request: vi.fn() } }));
const access = vi.hoisted(() => ({ edit: true }));
vi.mock('@/shared/api/access', () => ({ useCan: () => ({ permission: () => access.edit }) }));

const definition: EnumTypeDef = {
  id: 'classification', code: 'classification-tree', name: 'Дерево групп', group: null,
  createdAt: '', updatedAt: '', version: '42', supportsValueExtensions: true,
  protectedValueCodes: ['nomenclature', 'work-type'], usedValueCodes: ['in-use'],
  values: [
    { code: 'nomenclature', label: 'Номенклатура' },
    { code: 'work-type', label: 'Вид работ' },
    { code: 'equipment', label: 'Оборудование' },
    { code: 'in-use', label: 'Занятое дерево' },
  ],
};

function mount() {
  render(<QueryClientProvider client={new QueryClient()}>
    <MemoryRouter><ManagedEnumValues type={definition} /></MemoryRouter>
  </QueryClientProvider>);
}

afterEach(() => {
  cleanup();
  vi.clearAllMocks();
  access.edit = true;
});

it('защищает системные строки и закрепляет код сохранённого варианта', async () => {
  mount();
  expect(screen.queryByRole('button', { name: 'Переименовать «Номенклатура»' })).toBeNull();
  expect(screen.queryByRole('button', { name: 'Удалить «Вид работ»' })).toBeNull();
  expect(screen.queryByRole('button', { name: 'Удалить «Занятое дерево»' })).toBeNull();
  vi.mocked(apiClient.request).mockResolvedValueOnce({ data: { ...definition, version: '43' } });

  fireEvent.click(screen.getByRole('button', { name: 'Переименовать «Оборудование»' }));
  const dialog = await screen.findByRole('dialog', { name: 'Изменить подпись' });
  expect(within(dialog).getByRole('textbox', { name: 'Код значения' }).hasAttribute('readonly')).toBe(true);
  fireEvent.change(within(dialog).getByRole('textbox', { name: 'Название' }), { target: { value: 'Приборы' } });
  fireEvent.click(within(dialog).getByRole('button', { name: 'Сохранить' }));

  await waitFor(() => expect(apiClient.request).toHaveBeenCalledWith({
    method: 'put', url: '/enum-types/classification/values',
    headers: { 'If-Match': '42' }, data: { code: 'equipment', label: 'Приборы' },
  }));
});

it('показывает значения без команд правки в режиме чтения', () => {
  access.edit = false;
  mount();
  expect(screen.getByDisplayValue('Оборудование')).toBeTruthy();
  expect(screen.queryByRole('button', { name: 'Добавить значение' })).toBeNull();
  expect(screen.queryByRole('button', { name: 'Удалить «Оборудование»' })).toBeNull();
});
