// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { AxiosError } from 'axios';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import type { DocumentType } from '@/shared/api/types';
import { CatalogRecordReadView } from './CatalogRecordReadView';

const record = {
  id: 'record', displayName: 'Обычная запись', compositeTypeId: 'type',
  scope: 'System',
  data: {
    file: { $type: 'file', blobPath: 'tests/document.pdf', fileName: 'Акт.pdf', mimeType: 'application/pdf', size: 1024 },
    state: 'accepted',
  },
};

const { loadAttachmentBlob, get } = vi.hoisted(() => ({
  loadAttachmentBlob: vi.fn(() => new Promise<Blob>(() => {})),
  get: vi.fn(),
}));
let viewed: { id: string; displayName: string; compositeTypeId: string; scope: string; data: Record<string, unknown> };
vi.mock('@/shared/api/commonData', () => ({ useCommonDataEntry: () => ({ data: viewed }) }));
vi.mock('@/shared/api/client', () => ({ apiClient: { get } }));
vi.mock('@/shared/api/attachments', async importOriginal => ({
  ...await importOriginal<typeof import('@/shared/api/attachments')>(), loadAttachmentBlob,
}));
vi.mock('@/shared/api/primitiveTypes', () => ({ useListPrimitiveTypes: () => ({}) }));
vi.mock('@/shared/api/enumTypes', () => ({
  useListEnumTypes: () => ({ data: [{ id: 'states', values: [{ code: 'accepted', label: 'Принят' }] }] }),
}));
vi.mock('@/shared/api/nomenclatureGroups', () => ({ useNomenclatureContext: () => ({}) }));
vi.mock('../../common-data/NomenclatureMemberships', () => ({ NomenclatureMemberships: () => null }));

afterEach(cleanup);
beforeEach(() => {
  viewed = record;
  get.mockReset();
  loadAttachmentBlob.mockClear();
});

function documentType(id: string, parentId: string | null, fields: unknown[]): DocumentType {
  return {
    id, parentId, schema: { fields }, code: id, name: id, kind: 'Composite', isAbstract: false, allowsProxy: false,
    module: 'core', storage: 'SharedObject', editLevel: 'Open', visibility: 'Shared', readChannels: [],
    pluginBindings: {}, group: null, createdAt: '', updatedAt: '',
  };
}

function show(types: DocumentType[]) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(<QueryClientProvider client={client}>
    <CatalogRecordReadView id={viewed.id} typeName="Тип записи" allDocTypes={types} />
  </QueryClientProvider>);
}

it('показывает унаследованное вложение штатным контролом и подпись перечисления без действий правки', () => {
  const base = documentType('base', null, [{ key: 'file', title: 'Документ', type: 'file' }]);
  const type = documentType('type', base.id, [{ key: 'state', title: 'Состояние', type: 'enum', typeId: 'states' }]);
  show([base, type]);

  expect(screen.getByText('Документ')).toBeTruthy();
  const preview = screen.getByRole('button', { name: /Акт\.pdf/ });
  expect(screen.getByText('Состояние')).toBeTruthy();
  expect(screen.getByText('Принят')).toBeTruthy();
  expect(screen.queryByRole('button', { name: 'Удалить файл' })).toBeNull();
  expect(screen.queryByRole('button', { name: 'Сохранить' })).toBeNull();
  fireEvent.click(preview);
  expect(screen.getByRole('dialog', { name: 'Акт.pdf' })).toBeTruthy();
  expect(loadAttachmentBlob).toHaveBeenCalledWith('tests/document.pdf');
  expect(get).not.toHaveBeenCalled();
});

it('показывает значения всей цепочки прокси и сохраняет собственные переопределения', async () => {
  viewed = { ...record, data: { _baseRef: 'near', address: 'Адрес прокси', hidden: null } };
  const type = { ...documentType('type', null, [
    { key: 'taxId', title: 'ИНН', type: 'string' },
    { key: 'address', title: 'Почтовый адрес', type: 'string' },
    { key: 'file', title: 'Документ', type: 'file' },
    { key: 'city', title: 'Город', type: 'string' },
  ]), allowsProxy: true };
  get.mockResolvedValueOnce({ data: { ...record, id: 'near', data: {
    _baseRef: { id: 'far' }, city: 'Ближайший город', address: 'Адрес основы',
  } } }).mockResolvedValueOnce({ data: { ...record, id: 'far', data: {
    _baseRef: record.id, taxId: '7701234567', city: 'Дальний город', hidden: 'Скрытый текст', file: record.data.file,
  } } });

  show([type]);
  expect(await screen.findByText('7701234567')).toBeTruthy();
  expect(screen.getByText('Ближайший город')).toBeTruthy();
  expect(screen.getByText('Адрес прокси')).toBeTruthy();
  expect(screen.queryByText('Дальний город')).toBeNull();
  expect(screen.queryByText('Адрес основы')).toBeNull();
  expect(screen.queryByText('Скрытый текст')).toBeNull();
  expect(get.mock.calls.map(([url]) => url)).toEqual(['/common-data/near', '/common-data/far']);
  fireEvent.click(screen.getByRole('button', { name: /Акт\.pdf/ }));
  expect(loadAttachmentBlob).toHaveBeenCalledWith('tests/document.pdf');
});

it.each([403, 404])('оставляет свои значения, когда чтение основы вернуло %s', async status => {
  viewed = { ...record, data: { _baseRef: 'missing', address: 'Адрес прокси' } };
  const type = { ...documentType('type', null, []), allowsProxy: true };
  get.mockRejectedValueOnce(new AxiosError('Недоступно', undefined, undefined, undefined, {
    status,
  } as AxiosError['response']));

  show([type]);
  expect(await screen.findByText('Адрес прокси')).toBeTruthy();
  await waitFor(() => expect(screen.queryByText('Загрузка основы…')).toBeNull());
  expect(screen.queryByRole('alert')).toBeNull();
  expect(get.mock.calls.map(([url]) => url)).toEqual(['/common-data/missing']);
});

it.each([{ scope: 'Construction' }, { compositeTypeId: 'other-type' }])(
  'пропускает реквизиты основы с несовместимым типом или областью %s',
  async mismatched => {
    viewed = { ...record, data: { _baseRef: 'foreign-basis', address: 'Адрес прокси' } };
    const type = { ...documentType('type', null, []), allowsProxy: true };
    get.mockResolvedValueOnce({ data: {
      ...record, ...mismatched, id: 'foreign-basis', data: { _baseRef: 'next', taxId: 'Чужой ИНН' },
    } });

    show([type]);
    await waitFor(() => expect(screen.queryByText('Загрузка основы…')).toBeNull());
    expect(screen.getByText('Адрес прокси')).toBeTruthy();
    expect(screen.queryByText('Чужой ИНН')).toBeNull();
    expect(get.mock.calls.map(([url]) => url)).toEqual(['/common-data/foreign-basis']);
  },
);
