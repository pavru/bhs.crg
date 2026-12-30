// @vitest-environment jsdom
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, expect, it, vi } from 'vitest';
import { apiClient } from '@/shared/api/client';
import type { DocumentInstance, DocumentType } from '@/shared/api/types';
import { SnackbarProvider } from '@/shared/ui/SnackbarProvider';
import { QualityLinksTab } from './QualityLinksTab';

vi.mock('@/shared/api/client', () => ({ apiClient: { get: vi.fn(), post: vi.fn() } }));
afterEach(cleanup);

it('передаёт тип строки в подбор по истории и записывает предложенный сервером ключ', async () => {
  const instance: DocumentInstance = {
    id: 'act', documentSetId: 'set', documentTypeId: 'act-type', name: null, templateId: null,
    templateIds: null, templateParams: null, status: 'Draft', generatedFiles: [], sortOrder: 0,
    requisites: {}, pluginData: {}, createdAt: '', updatedAt: '',
  };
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
