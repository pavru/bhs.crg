// @vitest-environment jsdom
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router';
import { afterEach, expect, it, vi } from 'vitest';
import { apiClient } from '@/shared/api/client';
import { EMPLOYEE_CODE } from '@/shared/api/commonData';
import type { DocumentType } from '@/shared/api/types';
import { SnackbarProvider } from '@/shared/ui/SnackbarProvider';
import { EmployeesPage } from './EmployeesPage';

vi.mock('@/shared/api/client', () => ({ apiClient: { get: vi.fn(), post: vi.fn() } }));
vi.mock('@/shared/api/access', async importOriginal => ({
  ...await importOriginal<typeof import('@/shared/api/access')>(),
  useCan: () => ({ permission: (right: string) => right === 'core.employees.edit' }),
}));

const root: DocumentType = {
  id: 'root', name: 'Сотрудник', code: EMPLOYEE_CODE, kind: 'Composite', isAbstract: false, allowsProxy: false,
  parentId: null, module: 'core', storage: 'SharedObject', editLevel: 'Open', visibility: 'Shared', readChannels: [],
  ownDoorCode: EMPLOYEE_CODE, ownDoorRootId: 'root', schema: { fields: [] },
  pluginBindings: {}, group: null, createdAt: '', updatedAt: '',
};
const subtype = { ...root, id: 'subtype', name: 'Монтажник', code: 'Монтажник', parentId: root.id };
const ordinary = { ...root, id: 'ordinary', name: 'Подрядчик', code: 'Подрядчик', ownDoorCode: null, ownDoorRootId: null };

afterEach(() => { cleanup(); vi.resetAllMocks(); });

it.each([root, subtype])('отправляет создание сотрудника с типом $name в свою дверь', async type => {
  vi.mocked(apiClient.get).mockImplementation(async path => ({
    data: path === '/document-types' ? [ordinary, subtype, root] : [],
  }));
  vi.mocked(apiClient.post).mockResolvedValue({ data: { id: 'new' } });
  const cache = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(<QueryClientProvider client={cache}><MemoryRouter><SnackbarProvider>
    <EmployeesPage />
  </SnackbarProvider></MemoryRouter></QueryClientProvider>);

  fireEvent.click(await screen.findByRole('button', { name: 'Добавить сотрудника' }));
  const form = within(await screen.findByRole('dialog', { name: 'Новый сотрудник' }));
  expect((await form.findByRole('button', { name: 'Тип' })).textContent).toContain(root.name);
  if (type === subtype) {
    fireEvent.click(form.getByRole('button', { name: 'Тип' }));
    const picker = within(await screen.findByRole('dialog', { name: 'Выберите тип' }));
    expect(picker.queryByRole('option', { name: ordinary.name })).toBeNull();
    fireEvent.click(picker.getByRole('option', { name: subtype.name }));
  }
  fireEvent.change(form.getByLabelText('Наименование'), { target: { value: 'Пётр Петров' } });
  fireEvent.click(form.getByRole('button', { name: 'Создать' }));
  await waitFor(() => expect(apiClient.post).toHaveBeenCalledWith('/employees', expect.objectContaining({
    compositeTypeId: type.id, displayName: 'Пётр Петров',
  })));
});
