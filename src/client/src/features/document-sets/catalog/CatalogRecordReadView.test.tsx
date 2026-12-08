// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, expect, it, vi } from 'vitest';
import type { DocumentType } from '@/shared/api/types';
import { CatalogRecordReadView } from './CatalogRecordReadView';

const record = {
  id: 'record', displayName: 'Обычная запись', compositeTypeId: 'type',
  data: {
    file: { $type: 'file', blobPath: 'tests/document.pdf', fileName: 'Акт.pdf', mimeType: 'application/pdf', size: 1024 },
    state: 'accepted',
  },
};

const { loadAttachmentBlob } = vi.hoisted(() => ({ loadAttachmentBlob: vi.fn(() => new Promise<Blob>(() => {})) }));
vi.mock('@/shared/api/commonData', () => ({ useCommonDataEntry: () => ({ data: record }) }));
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

function documentType(id: string, parentId: string | null, fields: unknown[]): DocumentType {
  return {
    id, parentId, schema: { fields }, code: id, name: id, kind: 'Composite', isAbstract: false, allowsProxy: false,
    module: 'core', storage: 'SharedObject', editLevel: 'Open', visibility: 'Shared', readChannels: [],
    pluginBindings: {}, group: null, createdAt: '', updatedAt: '',
  };
}

it('показывает унаследованное вложение штатным контролом и подпись перечисления без действий правки', () => {
  const base = documentType('base', null, [{ key: 'file', title: 'Документ', type: 'file' }]);
  const type = documentType('type', base.id, [{ key: 'state', title: 'Состояние', type: 'enum', typeId: 'states' }]);
  render(<CatalogRecordReadView id={record.id} typeName="Тип записи" allDocTypes={[base, type]} />);

  expect(screen.getByText('Документ')).toBeTruthy();
  const preview = screen.getByRole('button', { name: /Акт\.pdf/ });
  expect(screen.getByText('Состояние')).toBeTruthy();
  expect(screen.getByText('Принят')).toBeTruthy();
  expect(screen.queryByRole('button', { name: 'Удалить файл' })).toBeNull();
  expect(screen.queryByRole('button', { name: 'Сохранить' })).toBeNull();
  fireEvent.click(preview);
  expect(screen.getByRole('dialog', { name: 'Акт.pdf' })).toBeTruthy();
  expect(loadAttachmentBlob).toHaveBeenCalledWith('tests/document.pdf');
});
