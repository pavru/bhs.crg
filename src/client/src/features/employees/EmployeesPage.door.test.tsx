// @vitest-environment jsdom
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router';
import { afterEach, expect, it, vi } from 'vitest';
import { apiClient } from '@/shared/api/client';
import { EMPLOYEE_CODE, WORK_TYPE_CODE } from '@/shared/api/commonData';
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
  parentId: 'person', module: 'core', storage: 'SharedObject', editLevel: 'Open', visibility: 'Shared', readChannels: [],
  ownDoorCode: EMPLOYEE_CODE, ownDoorRootId: 'root', schema: { fields: [] },
  pluginBindings: {}, group: null, createdAt: '', updatedAt: '',
};
const subtype = { ...root, id: 'subtype', name: 'Монтажник', code: 'Монтажник', parentId: root.id };
const workType = { ...root, id: 'work', name: 'Вид работы', code: WORK_TYPE_CODE, parentId: null,
  ownDoorCode: WORK_TYPE_CODE, ownDoorRootId: 'work' };
const person = { ...workType, id: 'person', name: 'Персона', code: 'Персона', parentId: workType.id };
const ordinary = { ...root, id: 'ordinary', name: 'Подрядчик', code: 'Подрядчик', parentId: null,
  ownDoorCode: null, ownDoorRootId: null };
const directory = [workType, person, ordinary, subtype, root];

afterEach(() => { cleanup(); vi.resetAllMocks(); vi.unstubAllGlobals(); });

async function openEmployeeForm() {
  const cache = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(<QueryClientProvider client={cache}><MemoryRouter><SnackbarProvider>
    <EmployeesPage />
  </SnackbarProvider></MemoryRouter></QueryClientProvider>);
  fireEvent.click(await screen.findByRole('button', { name: 'Добавить сотрудника' }));
  return within(await screen.findByRole('dialog', { name: 'Новый сотрудник' }));
}

it.each([
  { type: root, legacy: false },
  { type: subtype, legacy: false },
  { type: root, legacy: true },
  { type: subtype, legacy: true },
])('создаёт сотрудника типа $type.name в своей двери, прежний ответ: $legacy', async ({ type, legacy }) => {
  const response = legacy ? directory.map(item => {
    const legacyType: DocumentType = { ...item };
    delete legacyType.ownDoorCode;
    delete legacyType.ownDoorRootId;
    return legacyType;
  }) : directory;
  vi.mocked(apiClient.get).mockImplementation(async path => ({
    data: path === '/document-types' ? response : [],
  }));
  vi.mocked(apiClient.post).mockResolvedValue({ data: { id: 'new' } });
  const form = await openEmployeeForm();
  expect((await form.findByRole('button', { name: 'Тип' })).textContent).toContain(root.name);
  if (type === subtype) {
    fireEvent.click(form.getByRole('button', { name: 'Тип' }));
    const picker = within(await screen.findByRole('dialog', { name: 'Выберите тип' }));
    expect(picker.queryByRole('option', { name: ordinary.name })).toBeNull();
    expect(picker.queryByRole('option', { name: person.name })).toBeNull();
    // Использованный тип может быть одновременно среди недавних и в общем списке.
    fireEvent.click(picker.getAllByRole('option', { name: subtype.name })[0]);
  }
  fireEvent.change(form.getByLabelText('Наименование'), { target: { value: 'Пётр Петров' } });
  fireEvent.click(form.getByRole('button', { name: 'Создать' }));
  await waitFor(() => expect(apiClient.post).toHaveBeenCalledWith('/employees', expect.objectContaining({
    compositeTypeId: type.id, displayName: 'Пётр Петров',
  })));
});

it('показывает загрузку типов до открытия полей формы', async () => {
  let resolveTypes!: (types: DocumentType[]) => void;
  const pending = new Promise<DocumentType[]>(resolve => { resolveTypes = resolve; });
  vi.mocked(apiClient.get).mockImplementation(async path => ({
    data: path === '/document-types' ? await pending : [],
  }));

  const form = await openEmployeeForm();
  expect(form.getByRole('status').textContent).toContain('Загрузка типов сотрудников');
  expect(form.queryByLabelText('Наименование')).toBeNull();

  await act(async () => { resolveTypes(directory); });
  expect((await form.findByRole('button', { name: 'Тип' })).textContent).toContain(root.name);
  expect(form.queryByRole('status')).toBeNull();
});

it('показывает отказ загрузки и открывает форму после успешного повтора', async () => {
  let failTypes = true;
  vi.mocked(apiClient.get).mockImplementation(async path => {
    if (path !== '/document-types') return { data: [] };
    if (failTypes) throw new Error('API недоступен');
    return { data: directory };
  });

  const form = await openEmployeeForm();
  expect((await form.findByRole('alert')).textContent).toContain('Не удалось загрузить типы сотрудников');
  expect(form.queryByLabelText('Наименование')).toBeNull();

  failTypes = false;
  fireEvent.click(form.getByRole('button', { name: 'Повторить чтение' }));
  expect((await form.findByRole('button', { name: 'Тип' })).textContent).toContain(root.name);
});

it.each(['status', 'alert'])('на широком экране закрывает окно кнопкой «Отмена» в состоянии %s', async state => {
  vi.stubGlobal('matchMedia', vi.fn().mockImplementation((query: string) => ({
    matches: !query.includes('max-width'), addEventListener() {}, removeEventListener() {},
  })));
  vi.mocked(apiClient.get).mockImplementation(async path => {
    if (path !== '/document-types') return { data: [] };
    if (state === 'alert') throw new Error('API недоступен');
    return await new Promise(() => {});
  });

  const form = await openEmployeeForm();
  await form.findByRole(state);
  fireEvent.click(form.getByRole('button', { name: 'Отмена' }));
  await waitFor(() => expect(screen.queryByRole('dialog', { name: 'Новый сотрудник' })).toBeNull());
});
