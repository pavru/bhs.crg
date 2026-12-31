// @vitest-environment jsdom
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, expect, it, vi } from 'vitest';
import { apiClient } from '@/shared/api/client';
import { invalidateQualityMaterials, type LinkSuggestion } from '@/shared/api/qualityDocs';
import type { DocumentInstance, DocumentType } from '@/shared/api/types';
import { SnackbarProvider } from '@/shared/ui/SnackbarProvider';
import { QualityLinksTab } from './QualityLinksTab';

vi.mock('@/shared/api/client', () => ({ apiClient: { get: vi.fn(), post: vi.fn() } }));
afterEach(() => { cleanup(); vi.resetAllMocks(); });

const instance: DocumentInstance = {
  id: 'act', documentSetId: 'set', documentTypeId: 'act-type', name: null, templateId: null,
  templateIds: null, templateParams: null, status: 'Draft', generatedFiles: [], sortOrder: 0,
  requisites: {}, pluginData: {}, createdAt: '', updatedAt: 'same-version',
};

it('передаёт тип строки в подбор по истории и записывает предложенный сервером ключ', async () => {
  const types: DocumentType[] = ['article', 'batch'].map(id => ({
    id, code: id, name: id, kind: 'Composite', parentId: null, module: 'core', isAbstract: false,
    allowsProxy: false, pluginBindings: {}, group: null, storage: 'SharedObject', visibility: 'Shared',
    editLevel: 'Open', readChannels: [], createdAt: '', updatedAt: '',
    schema: { fields: [
      { key: 'Код', type: 'string', title: id === 'article' ? 'Артикул' : 'Партия',
        tags: id === 'article' ? ['identity:1'] : [] },
      { key: 'Наименование', type: 'string', tags: ['identity:2'] },
      { key: 'Качество', type: 'complex', tags: ['material.qualityDocLink'] },
    ] },
  }));
  const rows = [
    { key: 'uuid | провод', label: 'Провод', idValues: ['Провод'], materialTypeId: 'article' },
    { key: 'uuid | изолятор', label: 'Изолятор', idValues: ['Изолятор'], materialTypeId: 'batch' },
  ];
  vi.mocked(apiClient.get).mockImplementation(async url => ({
    data: url === '/quality-docs/materials/act' ? rows : [],
  }));
  const [first] = rows;
  vi.mocked(apiClient.post).mockImplementation(async url => ({
    data: url === '/quality-docs/suggest' ? [{
      materialKey: first.key, materialName: first.label, qualityDocumentId: 'certificate',
      docDisplayName: 'Сертификат на провод', score: 1,
    }] : { linked: 1 },
  }));
  render(
    <QueryClientProvider client={new QueryClient()}>
      <SnackbarProvider>
        <QualityLinksTab instance={instance} setId="set" allDocTypes={types} />
      </SnackbarProvider>
    </QueryClientProvider>,
  );
  await screen.findByText('Изолятор');
  fireEvent.click(screen.getByRole('button', { name: 'Предложить по истории' }));
  await waitFor(() => expect(apiClient.post).toHaveBeenCalledWith('/quality-docs/suggest', {
    setId: 'set', materials: rows.map(row => ({ key: row.key, name: row.label, materialTypeId: row.materialTypeId })),
  }));
  fireEvent.click(await screen.findByRole('button', { name: 'Применить выбранные (1)' }));
  await waitFor(() => expect(apiClient.post).toHaveBeenCalledWith('/quality-docs/links', {
    scope: 'Set', scopeId: 'set', qualityDocumentId: 'certificate',
    materials: [{ key: first.key, label: first.label, materialTypeId: first.materialTypeId }],
  }));
});

it.each([
  { late: true, typeChanged: true }, { late: false, typeChanged: true }, { late: true, typeChanged: false },
])('отклоняет подбор из прежнего чтения материалов ($late, $typeChanged)', async ({ late, typeChanged }) => {
  const original = {
    key: '0982ca87-da5b-493d-8b26-78a5767c0fc0 | провод',
    label: 'Провод', idValues: ['Провод'], materialTypeId: 'article-type',
  };
  const suggestion: LinkSuggestion = {
    materialKey: original.key, materialName: original.label, qualityDocumentId: 'article-certificate',
    docDisplayName: 'Сертификат из истории артикула', score: 1,
  };
  let rows = [original];
  vi.mocked(apiClient.get).mockImplementation(async url => ({
    data: url === '/quality-docs/materials/act' ? rows : [],
  }));
  let finishSuggestion!: (result: { data: LinkSuggestion[] }) => void;
  const request = new Promise<{ data: LinkSuggestion[] }>(resolve => { finishSuggestion = resolve; });
  vi.mocked(apiClient.post).mockReturnValueOnce(request);

  const cache = new QueryClient();
  render(<QueryClientProvider client={cache}><SnackbarProvider>
    <QualityLinksTab instance={instance} setId="set" allDocTypes={[]} />
  </SnackbarProvider></QueryClientProvider>);
  await screen.findByText(original.label);
  fireEvent.click(screen.getByRole('button', { name: 'Предложить по истории' }));
  expect(apiClient.post).toHaveBeenCalledExactlyOnceWith('/quality-docs/suggest', {
    setId: 'set', materials: [{ key: original.key, name: original.label, materialTypeId: original.materialTypeId }],
  });

  const apply = { name: 'Применить выбранные (1)' };
  if (!late) {
    finishSuggestion({ data: [suggestion] });
    await screen.findByRole('button', apply);
  }
  if (typeChanged) rows = [{ ...original, materialTypeId: 'batch-type' }];
  await act(() => invalidateQualityMaterials(cache));
  if (late) finishSuggestion({ data: [suggestion] });
  else fireEvent.click(screen.getByRole('button', apply));
  expect(await screen.findByText(/Материалы изменились или ещё загружаются/)).toBeDefined();
  expect(apiClient.post).toHaveBeenCalledTimes(1);
  expect(screen.queryByRole('button', apply)).toBeNull();
});

it.each([false, true])('учитывает сохранённую связь при переходе к другому сертификату (перечитывание: %s)', async reread => {
  const rows = [
    { key: 'кабель | 0982ca87-da5b-493d-8b26-78a5767c0fc0', label: 'Кабель', idValues: ['Кабель'], materialTypeId: 'material' },
    { key: 'провод | 67150255-0156-45c5-87bd-02bb52492711', label: 'Провод', idValues: ['Провод'], materialTypeId: 'material' },
  ];
  const suggestions = rows.map((row, index) => ({
    materialKey: row.key, materialName: row.label, qualityDocumentId: `certificate-${index}`,
    docDisplayName: `Сертификат на ${row.label}`, score: 1,
  }));
  vi.mocked(apiClient.get).mockImplementation(async url => ({ data: url === '/quality-docs/materials/act' ? rows : [] }));
  let finishFirst!: (response: { data: { linked: number } }) => void;
  const first = new Promise<{ data: { linked: number } }>(resolve => { finishFirst = resolve; });
  vi.mocked(apiClient.post).mockResolvedValueOnce({ data: suggestions }).mockReturnValueOnce(first)
    .mockResolvedValue({ data: { linked: 1 } });
  const cache = new QueryClient();
  render(<QueryClientProvider client={cache}><SnackbarProvider>
    <QualityLinksTab instance={instance} setId="set" allDocTypes={[]} />
  </SnackbarProvider></QueryClientProvider>);
  await screen.findByText(rows[0].label);
  fireEvent.click(screen.getByRole('button', { name: 'Предложить по истории' }));
  fireEvent.click(await screen.findByRole('button', { name: 'Применить выбранные (2)' }));
  const payload = (index: number) => ({
    scope: 'Set', scopeId: 'set', qualityDocumentId: suggestions[index].qualityDocumentId,
    materials: [{ key: rows[index].key, label: rows[index].label, materialTypeId: rows[index].materialTypeId }],
  });
  await waitFor(() => expect(apiClient.post).toHaveBeenNthCalledWith(2, '/quality-docs/links', payload(0)));
  if (reread) await act(() => invalidateQualityMaterials(cache));
  finishFirst({ data: { linked: 1 } });
  if (reread) {
    expect(await screen.findByText(/Часть связей сохранена.*Повторите подбор по истории/)).toBeDefined();
    expect(apiClient.post).toHaveBeenCalledTimes(2);
  } else {
    await waitFor(() => expect(apiClient.post).toHaveBeenNthCalledWith(3, '/quality-docs/links', payload(1)));
  }
});

it.each([
  { stable: true, pickerOpen: false }, { stable: false, pickerOpen: false },
  { stable: true, pickerOpen: true }, { stable: false, pickerOpen: true },
])('перечитывает массовый выбор при изменении UUID ($stable, подбор открыт: $pickerOpen)', async ({ stable, pickerOpen }) => {
  const cable = {
    key: 'кабель | 0982ca87-da5b-493d-8b26-78a5767c0fc0', legacyKey: 'кабель | ',
    label: 'Кабель · м', idValues: ['Кабель'], materialTypeId: 'material',
  };
  const wire = {
    key: 'провод | 67150255-0156-45c5-87bd-02bb52492711', legacyKey: 'провод | ',
    label: 'Провод · м', idValues: ['Провод'], materialTypeId: 'material',
  };
  const library = [{ id: 'certificate', documentTypeId: 'cert-type', displayName: 'Сертификат на провод',
    requisites: {}, source: 'Manual', scope: 'System', createdAt: '', updatedAt: '' }];
  let rows = [cable, wire];
  vi.mocked(apiClient.get).mockImplementation(async url => ({ data:
    url === '/quality-docs/materials/act' ? rows : url === '/quality-docs' ? library : [] }));
  vi.mocked(apiClient.post).mockResolvedValue({ data: { linked: 1 } });
  const cache = new QueryClient();
  render(<QueryClientProvider client={cache}><SnackbarProvider>
    <QualityLinksTab instance={instance} setId="set" allDocTypes={[]} />
  </SnackbarProvider></QueryClientProvider>);
  const cableCheckbox = () => screen.getByRole<HTMLInputElement>('checkbox', { name: 'Выбрать «Кабель · м»' });
  const wireCheckbox = () => screen.getByRole<HTMLInputElement>('checkbox', { name: 'Выбрать «Провод · м»' });
  const bulkAction = { name: 'Связать выбранные' };
  await screen.findByRole('checkbox', { name: 'Выбрать «Кабель · м»' });
  fireEvent.click(cableCheckbox());
  fireEvent.click(wireCheckbox());
  const bulkTitle = { name: 'Документ качества для 2 материал(ов)' };
  if (pickerOpen) {
    fireEvent.click(screen.getByRole('button', bulkAction));
    await screen.findByRole('dialog', bulkTitle);
  }

  rows = [
    { ...cable, key: 'кабель | 72c1e833-e267-4eba-8a02-19059049410a' },
    stable ? wire : { ...wire, key: 'провод | 4aeb0d65-5ee2-4eac-9999-062fa713e126' },
  ];
  await act(() => invalidateQualityMaterials(cache));
  await waitFor(() => expect(cableCheckbox().checked).toBe(false));
  expect(wireCheckbox().checked).toBe(stable);
  expect(screen.queryByRole('dialog', bulkTitle)).toBeNull();
  expect(apiClient.post).not.toHaveBeenCalled();
  if (stable) {
    const selection = screen.getByRole('region', { name: 'Выбор строк' });
    expect(within(selection).getByText('Выбрано: 1')).toBeDefined();
    fireEvent.click(within(selection).getByRole('button', bulkAction));
    await screen.findByRole('dialog', { name: 'Документ качества: Провод · м' });
    fireEvent.click(await screen.findByRole('button', { name: /Сертификат на провод/ }));
    await waitFor(() => expect(apiClient.post).toHaveBeenCalledExactlyOnceWith('/quality-docs/links', {
      scope: 'Set', scopeId: 'set', qualityDocumentId: 'certificate',
      materials: [{ key: wire.key, label: wire.label, materialTypeId: wire.materialTypeId }],
    }));
  } else {
    expect(screen.queryByRole('region', { name: 'Выбор строк' })).toBeNull();
    expect(screen.queryByRole('button', bulkAction)).toBeNull();
    rows = [cable, wire];
    await act(() => invalidateQualityMaterials(cache));
    expect(cableCheckbox().checked).toBe(false);
    expect(wireCheckbox().checked).toBe(false);
  }
});

it.each(['one', 'both', 'version', 'unchanged'] as const)('проверяет ключи перед второй областью записи (%s)', async change => {
  const cable = {
    key: 'кабель | 0982ca87-da5b-493d-8b26-78a5767c0fc0', legacyKey: 'кабель | ',
    label: 'Кабель · м', idValues: ['Кабель'], materialTypeId: 'material',
  };
  const wire = {
    key: 'провод | 67150255-0156-45c5-87bd-02bb52492711', legacyKey: 'провод | ',
    label: 'Провод · м', idValues: ['Провод'], materialTypeId: 'material',
  };
  const library = [{ id: 'certificate', documentTypeId: 'cert-type', displayName: 'Сертификат на кабель и провод',
    requisites: {}, source: 'Manual', scope: 'System', createdAt: '', updatedAt: '' }];
  const existing = [
    { id: 'link-a', scope: 'System', materialKey: cable.key, qualityDocumentId: 'old-a',
      qualityDocumentName: 'Первый прежний сертификат', createdAt: '', updatedAt: '' },
    { id: 'link-b', scope: 'Set', scopeId: 'set', materialKey: wire.key, qualityDocumentId: 'old-b',
      qualityDocumentName: 'Второй прежний сертификат', createdAt: '', updatedAt: '' },
  ];
  let rows = [cable, wire];
  vi.mocked(apiClient.get).mockImplementation(async (url, config) => ({ data:
    url === '/quality-docs/materials/act' ? rows : url === '/quality-docs' ? library :
      url === '/quality-docs/links' ? existing.filter(link => link.scope === config?.params?.scope) : [] }));
  let finishFirst!: (response: { data: { linked: number } }) => void;
  const first = new Promise<{ data: { linked: number } }>(resolve => { finishFirst = resolve; });
  vi.mocked(apiClient.post).mockReturnValueOnce(first).mockResolvedValue({ data: { linked: 1 } });
  const cache = new QueryClient();
  render(<QueryClientProvider client={cache}><SnackbarProvider>
    <QualityLinksTab instance={instance} setId="set" allDocTypes={[]} />
  </SnackbarProvider></QueryClientProvider>);
  const cableCheckbox = () => screen.getByRole<HTMLInputElement>('checkbox', { name: 'Выбрать «Кабель · м»' });
  const wireCheckbox = () => screen.getByRole<HTMLInputElement>('checkbox', { name: 'Выбрать «Провод · м»' });
  await waitFor(() => expect(screen.getAllByRole('button', { name: 'Перепривязать к другому документу' })).toHaveLength(2));
  fireEvent.click(cableCheckbox());
  fireEvent.click(wireCheckbox());
  fireEvent.click(screen.getByRole('button', { name: 'Связать выбранные' }));
  const title = { name: 'Документ качества для 2 материал(ов)' };
  const dialog = await screen.findByRole('dialog', title);
  fireEvent.click(await within(dialog).findByRole('button', { name: /Сертификат на кабель и провод/ }));
  await waitFor(() => expect(apiClient.post).toHaveBeenCalledExactlyOnceWith('/quality-docs/links', {
    scope: 'System', scopeId: null, qualityDocumentId: 'certificate',
    materials: [{ key: cable.key, label: cable.label, materialTypeId: cable.materialTypeId }],
  }));

  if (change === 'one' || change === 'both') {
    rows = [
      change === 'both' ? { ...cable, key: 'кабель | 72c1e833-e267-4eba-8a02-19059049410a' } : cable,
      { ...wire, key: 'провод | 4aeb0d65-5ee2-4eac-9999-062fa713e126' },
    ];
    await act(() => invalidateQualityMaterials(cache));
    await waitFor(() => expect(wireCheckbox().checked).toBe(false));
    expect(cableCheckbox().checked).toBe(change === 'one');
    expect(screen.queryByRole('dialog', title)).toBeNull();
  }
  if (change === 'version') {
    await act(() => cache.setQueryData(['document-sets', 'set'], {
      instances: [{ ...instance, updatedAt: 'next-version' }],
    }));
  }
  expect(apiClient.post).toHaveBeenCalledTimes(1);

  finishFirst({ data: { linked: 1 } });
  if (change !== 'unchanged') {
    expect(await screen.findByText(/Часть связей сохранена/)).toBeDefined();
    expect(apiClient.post).toHaveBeenCalledTimes(1);
    return;
  }
  await waitFor(() => expect(apiClient.post).toHaveBeenNthCalledWith(2, '/quality-docs/links', {
    scope: 'Set', scopeId: 'set', qualityDocumentId: 'certificate',
    materials: [{ key: wire.key, label: wire.label, materialTypeId: wire.materialTypeId }],
  }));
});
