// @vitest-environment jsdom
import type { ReactNode } from 'react';
import { afterEach, beforeAll, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, Route, Routes } from 'react-router';
import { ACCESS_KEY } from '@/shared/api/access';
import { apiClient } from '@/shared/api/client';
import type { CatalogScope, DataSetBinding, DataSetFile, DataSetProcessingTemplate, DocumentInstance, GostGrouping } from '@/shared/api/types';
import { SnackbarProvider } from '@/shared/ui/SnackbarProvider';
import { EntryDataSetBindings } from '@/features/document-sets/catalog/EntryDataSetBindings';
import { DataSetsTab } from '@/features/document-sets/editor/DataSetsTab';
import { DataSetsPage } from './DataSetsPage';
import { DataSetsResource } from './DataSetsResource';
import { PdfGroupingEditor } from './PdfGroupingEditor';

vi.mock('@/shared/api/client', () => ({
  apiClient: { get: vi.fn(), post: vi.fn(), put: vi.fn(), delete: vi.fn() },
}));

beforeAll(() => {
  globalThis.ResizeObserver ??= class { observe() {} unobserve() {} disconnect() {} } as typeof ResizeObserver;
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  vi.resetAllMocks();
  localStorage.clear();
});

const file: DataSetFile = {
  id: 'pdf', name: 'Исполнительные схемы', format: 'Pdf', scope: 'System', scopeId: null,
  createdAt: '2026-12-01T00:00:00Z', preprocessingProfile: 'gost-titleblock',
  sources: [{
    id: 'source', fileId: 'pdf', name: 'Листы', sheetOrPath: 'gost-documents', cachedSchema: '[]',
    columnExpressions: null, cachedRowCount: 1, rowFilter: null, computedColumns: null, sortSpec: null,
    recognitionStale: false, processingVersion: '1', materializationVersion: '1', tags: null,
    materializeMapping: null, materializeTypeId: null,
  }],
};
const template: DataSetProcessingTemplate = {
  id: 'tpl', name: 'Рабочий шаблон', sheetOrPath: 'Лист 1', columnExpressions: null, rowFilter: null,
  computedColumns: null, sortSpec: null, createdAt: file.createdAt, updatedAt: file.createdAt,
};
const grouping: GostGrouping = {
  groups: [{ kind: 'Document', code: 'ЭС', name: 'Схема питания', pageIndices: [0],
    tags: ['gostDoc.specification'], profileId: 'profile' }],
  pageCount: 1, manuallyEdited: true, missingParts: 1,
};
const binding: DataSetBinding = {
  id: 'b1', ownerId: 'doc', sourceId: 'source', targetFieldKey: null, mapping: { number: 'Номер' },
  source: { ...file.sources[0], file, recognitionStale: true, recognizeScope: 'File' },
};

function mount(children: ReactNode, canEdit: boolean, initialPath = '/datasets?file=pdf', dataSet = file) {
  const permissions = canEdit ? ['core.datasets.read', 'core.datasets.edit'] : ['core.datasets.read'];
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  client.setQueryData(ACCESS_KEY, { permissions, modules: [] });
  vi.mocked(apiClient.post).mockResolvedValue({ data: null });
  vi.mocked(apiClient.get).mockImplementation(async (url, config) => {
    switch (url) {
      case '/datasets/files':
        return { data: [{ ...dataSet, scope: config?.params?.scope ?? 'System', scopeId: config?.params?.scopeId ?? null }] };
      case '/datasets/files/pdf/pages': return { data: grouping };
      case '/recognition-profiles': return { data: [{ id: 'profile', name: 'Профиль ведомости', kindInfo: { isTabular: true } }] };
      case '/datasets/files/pdf/pages/0/thumbnail': return { data: new Blob() };
      case '/datasets/sources/source/preview': return { data: { columns: ['Номер'], rows: [['ЭС-01']], totalRows: 1 } };
      case '/datasets/processing-templates': return { data: [template] };
      case '/datasets/bindings': return { data: [binding] };
      case '/datasets/bindings/preview': return { data: [{
        bindingId: 'b1', sourceName: 'Листы', fileName: file.name, mode: 'scalar', totalRows: 1,
        columns: [{ key: 'number', label: 'Номер' }], data: { number: 'ЭС-01' },
      }] };
      default: return { data: [] };
    }
  });

  return render(
    <QueryClientProvider client={client}>
      <MemoryRouter initialEntries={[initialPath]}>
        <SnackbarProvider>{children}</SnackbarProvider>
      </MemoryRouter>
    </QueryClientProvider>,
  );
}

const scopes: CatalogScope[] = ['System', 'Construction', 'Section', 'Set'];

it.each(scopes)('сохраняет чтение файлов и источников на уровне %s', async scope => {
  mount(<DataSetsResource scope={scope} scopeId={scope === 'System' ? undefined : 'scope'} />, false);
  expect(await screen.findByRole('button', { name: 'Скачать оригинальный файл' })).toBeDefined();
  expect(screen.getByRole('button', { name: 'Просмотреть результат обработки' })).toBeDefined();
  fireEvent.keyDown(screen.getByRole('button', { name: 'Действия над источником' }), { key: 'Enter' });
  expect(await screen.findByRole('menuitem', { name: 'Экспорт' })).toBeDefined();
  expect(screen.getAllByRole('menuitem')).toHaveLength(1);
  expect(screen.queryByRole('button', { name: /Добавить источник|Загрузить файл|Обновить файл|Удалить набор|Распознать/ })).toBeNull();
});

it('читатель открывает предпросмотр сохранённой материализации без действий записи', async () => {
  const configuredFile = {
    ...file, sources: [{ ...file.sources[0], materializeTypeId: 'type', materializeMapping: { number: 'Номер' } }],
  };
  mount(<DataSetsResource scope="System" />, false, undefined, configuredFile);
  const previewPath = '/datasets/sources/source/materialization/preview';
  vi.mocked(apiClient.post).mockImplementation(async url => ({
    data: url === previewPath
      ? { typeId: 'type', totalRows: 2, rows: [{ number: 'Материализованное значение' }],
        skipped: [{ rowNumber: 2, reason: 'Не выбран вариант' }], error: null }
      : null,
  }));

  fireEvent.keyDown(await screen.findByRole('button', { name: 'Действия над источником' }), { key: 'Enter' });
  fireEvent.keyDown(await screen.findByRole('menuitem', { name: 'Предпросмотр материализации' }), { key: 'Enter' });
  const dialog = within(await screen.findByRole('dialog', { name: 'Предпросмотр материализации «Листы»' }));
  expect(await dialog.findByText('Материализованное значение')).toBeDefined();
  expect(dialog.getByText('Пропущено строк: 1')).toBeDefined();
  expect(dialog.queryByRole('button', { name: 'Сохранить' })).toBeNull();
  expect(dialog.queryByRole('combobox')).toBeNull();
  expect(apiClient.post).toHaveBeenCalledWith(previewPath, {
    typeId: null, mapping: null, discriminator: null, byIdColumn: null,
  });
  expect(apiClient.put).not.toHaveBeenCalled();
  expect(apiClient.get).not.toHaveBeenCalledWith('/document-types', expect.anything());
});

it('сохраняет редактору запись файлов и настройку источников', async () => {
  mount(<DataSetsResource scope="Set" scopeId="set" />, true);
  expect(await screen.findByRole('button', { name: 'Скачать оригинальный файл' })).toBeDefined();
  for (const name of [/Загрузить файл/, /Обновить файл/, /Удалить набор/, /Добавить источник/, /Распознать заново/, /Профили распознавания набора/]) {
    expect(screen.getByRole('button', { name })).toBeDefined();
  }
  fireEvent.keyDown(screen.getByRole('button', { name: 'Действия над источником' }), { key: 'Enter' });
  for (const name of [/Фильтрация строк/, /Сохранить как шаблон/, /Применить шаблон/, /Экспорт/, /Удалить источник/]) {
    expect(await screen.findByRole('menuitem', { name })).toBeDefined();
  }
});

it.each(['из карточки', 'по адресу'])('читатель просматривает разбиение PDF %s', async entry => {
  vi.stubGlobal('URL', Object.assign(class extends URL {}, {
    createObjectURL: () => 'blob:page', revokeObjectURL: vi.fn(),
  }));
  const fromCard = entry === 'из карточки';
  mount(
    <Routes>
      <Route path="/datasets" element={<DataSetsResource scope="System" />} />
      <Route path="/datasets/files/:fileId/grouping" element={<PdfGroupingEditor />} />
    </Routes>, false, fromCard ? '/datasets?file=pdf' : '/datasets/files/pdf/grouping',
  );
  if (fromCard) fireEvent.click(await screen.findByRole('button', { name: 'Просмотреть разбиение' }));
  expect(await screen.findByText(/Схема питания/)).toBeDefined();
  expect(await screen.findByRole('img', { name: 'Страница 1' })).toBeDefined();
  expect(screen.getByText('Тип таблицы: Спецификация / ведомость')).toBeDefined();
  expect(await screen.findByText('Профиль распознавания: Профиль ведомости')).toBeDefined();
  expect(screen.queryByRole('button', { name: /Сохранить|Вырезать|Перераспознать|Расформировать|^Таблица$/ })).toBeNull();
  expect(screen.queryByRole('combobox', { name: /тип таблицы|профиль распознавания/i })).toBeNull();
  fireEvent.click(screen.getByRole('button', { name: 'Просмотреть лист крупно' }));
  expect(await screen.findByRole('dialog', { name: 'Лист 1' })).toBeDefined();
  expect(await screen.findByRole('img', { name: 'Лист 1' })).toBeDefined();
});

it('редактор видит действия в сохранённом разбиении PDF', async () => {
  mount(<Routes><Route path="/datasets/files/:fileId/grouping" element={<PdfGroupingEditor />} /></Routes>,
    true, '/datasets/files/pdf/grouping');
  expect(await screen.findByRole('button', { name: 'Сохранить' })).toBeDefined();
  for (const name of [/Вырезать документы заново/, /Перераспознать/, /Расформировать/, /^Таблица$/]) {
    expect(screen.getByRole('button', { name })).toBeDefined();
  }
  expect(screen.getByRole('combobox', { name: /тип таблицы/i })).toBeDefined();
  expect(screen.getByRole('combobox', { name: /профиль распознавания/i })).toBeDefined();
});

it.each([false, true])('доступ к шаблонам обработки из DataSetsPage (запись %s)', async canEdit => {
  mount(<DataSetsPage />, canEdit);
  fireEvent.click(screen.getByRole('button', { name: 'Шаблоны обработки' }));
  const dialog = within(screen.getByRole('dialog', { name: 'Шаблоны обработки' }));
  expect(await dialog.findByText(template.name)).toBeDefined();
  expect(dialog.getByText('Extraction')).toBeDefined();
  if (!canEdit) {
    expect(dialog.queryByRole('button', { name: /Добавить шаблон|Редактировать|Удалить/ })).toBeNull();
    return;
  }

  vi.mocked(apiClient.post).mockResolvedValue({ data: template });
  vi.mocked(apiClient.put).mockResolvedValue({ data: template });
  vi.mocked(apiClient.delete).mockResolvedValue({ data: null });
  fireEvent.click(dialog.getByRole('button', { name: 'Добавить шаблон' }));
  fireEvent.change(dialog.getByRole('textbox', { name: 'Название шаблона' }), { target: { value: 'Новый рецепт' } });
  fireEvent.click(dialog.getByRole('button', { name: 'Сохранить' }));
  await waitFor(() => expect(apiClient.post).toHaveBeenCalledWith('/datasets/processing-templates',
    expect.objectContaining({ name: 'Новый рецепт' })));
  await waitFor(() => expect(dialog.queryByRole('textbox', { name: 'Название шаблона' })).toBeNull());

  fireEvent.click(dialog.getByRole('button', { name: 'Редактировать' }));
  fireEvent.change(dialog.getByRole('textbox', { name: 'Название шаблона' }), { target: { value: 'Исправленный рецепт' } });
  fireEvent.click(dialog.getByRole('button', { name: 'Сохранить' }));
  await waitFor(() => expect(apiClient.put).toHaveBeenCalledWith('/datasets/processing-templates/tpl',
    expect.objectContaining({ name: 'Исправленный рецепт' })));
  await waitFor(() => expect(dialog.queryByRole('textbox', { name: 'Название шаблона' })).toBeNull());

  fireEvent.click(dialog.getByRole('button', { name: 'Удалить' }));
  fireEvent.click(dialog.getByRole('button', { name: 'Да' }));
  await waitFor(() => expect(apiClient.delete).toHaveBeenCalledWith('/datasets/processing-templates/tpl'));
});

it.each([false, true])('предпросмотр и действия привязок документа и общих данных (запись %s)', async canEdit => {
  const instance = { id: 'doc' } as DocumentInstance;
  mount(
    <>
      <section aria-label="Документ">
        <DataSetsTab instance={instance} setId="set" schemaFields={[]} allDocTypes={[]} docType={undefined} />
      </section>
      <section aria-label="Общие данные">
        <EntryDataSetBindings entryId="entry" bindings={[binding]} schemaFields={[]} allDocTypes={[]}
          scope="System" scopeId={null} />
      </section>
    </>, canEdit,
  );
  const documentTab = within(screen.getByRole('region', { name: 'Документ' }));
  const entryTab = within(screen.getByRole('region', { name: 'Общие данные' }));
  expect(await documentTab.findByText('Листы')).toBeDefined();
  expect(entryTab.getByText('Листы')).toBeDefined();
  for (const tab of [documentTab, entryTab]) {
    expect(tab.getByText('устарело')).toBeDefined();
    for (const name of ['Редактировать маппинг', 'Удалить', 'Перераспознать источник']) {
      expect(!!tab.queryByRole('button', { name })).toBe(canEdit);
    }
  }
  expect(!!documentTab.queryByRole('button', { name: 'Добавить источник данных' })).toBe(canEdit);
  expect(!!documentTab.queryByRole('button', { name: 'Из шаблона' })).toBe(canEdit);
  expect(!!entryTab.queryByRole('button', { name: 'Привязать источник данных' })).toBe(canEdit);
  fireEvent.click(documentTab.getByRole('button', { name: 'Проверить данные' }));
  expect(await documentTab.findByText('ЭС-01')).toBeDefined();
});
