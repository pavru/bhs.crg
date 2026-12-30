// @vitest-environment jsdom
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, expect, it, vi } from 'vitest';
import { apiClient } from '@/shared/api/client';
import { invalidateQualityMaterials } from '@/shared/api/qualityDocs';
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
