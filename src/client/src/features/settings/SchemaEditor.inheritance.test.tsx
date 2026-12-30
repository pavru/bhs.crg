// @vitest-environment jsdom
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import { apiClient } from '@/shared/api/client';
import type { SchemaDefinition } from '@/shared/api/schema';
import type { DocumentType } from '@/shared/api/types';
import { SnackbarProvider } from '@/shared/ui/SnackbarProvider';
import { SchemaEditor } from './SchemaEditor';
import { TypeEditorProvider } from './typeEditorRegistry';

vi.mock('@/shared/api/client', () => ({ apiClient: { get: vi.fn(), put: vi.fn(), post: vi.fn() } }));

beforeEach(() => {
  vi.mocked(apiClient.get).mockResolvedValue({ data: [] });
  vi.mocked(apiClient.post).mockResolvedValue({ data: { changed: false } });
  vi.mocked(apiClient.put).mockResolvedValue({ data: {} });
});
afterEach(() => {
  cleanup();
  vi.clearAllMocks();
});

function type(id: string, schema: DocumentType['schema'], extra: Partial<DocumentType> = {}): DocumentType {
  return {
    id, code: id, name: id, schema, kind: 'Composite', parentId: null, isAbstract: false, allowsProxy: false,
    module: 'core', storage: 'SharedObject', editLevel: 'Open', visibility: 'Shared', readChannels: [],
    pluginBindings: {}, group: null, createdAt: '', updatedAt: '',
    definitionActions: { editMetadata: true, editSchema: true, editFieldTitles: true, editPrint: true, duplicate: true, delete: true },
    ...extra,
  };
}

function openEditor(child: DocumentType, ancestors: DocumentType[]) {
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const publish = vi.fn<(key: string, dirty: boolean, save: () => Promise<void>) => void>();
  render(<QueryClientProvider client={queryClient}>
    <SnackbarProvider>
      <TypeEditorProvider value={{ publish, unpublish: vi.fn() }}>
        <SchemaEditor docType={child} allDocTypes={[...ancestors, child]} onSelectType={vi.fn()} />
      </TypeEditorProvider>
    </SnackbarProvider>
  </QueryClientProvider>);
  return async (expectedError?: string) => {
    const registration = publish.mock.lastCall;
    expect(registration?.[1]).toBe(true);
    await act(async () => {
      const saved = registration?.[2]();
      if (expectedError) await expect(saved).rejects.toThrow(expectedError);
      else await saved;
    });
    const [url, body] = vi.mocked(apiClient.put).mock.lastCall ?? [];
    expect(url).toBe(`/document-types/${child.id}/schema`);
    return JSON.parse((body as { schema: string }).schema) as SchemaDefinition;
  };
}

const inclusion = (key: string) => screen.getByRole<HTMLButtonElement>('switch', { name: `Поле ${key}: включено` });

it.each(['ЕдиницаИзмерения', 'Подтип единицы'])('предлагает перенос ключа только после успешного сохранения %s', async code => {
  const root = type('ЕдиницаИзмерения', { fields: [] });
  const unit = type(code, { fields: [{ key: 'КраткоеИмя', title: 'Краткое имя', type: 'string' }] },
    code === root.id ? {} : { parentId: root.id });
  const apply = openEditor(unit, code === root.id ? [] : [root]);
  const oldKey = 'КраткоеИмя';
  const newKey = 'Обозначение';
  const migrationUrl = `/document-types/${unit.id}/migrate-field-key`;
  fireEvent.click(screen.getByRole('button', { name: /Краткое имя/ }));
  fireEvent.change(screen.getByRole('textbox', { name: 'Ключ поля' }), { target: { value: newKey } });

  const refusal = 'Для переноса ключей системных единиц измерения требуется предметное право.';
  vi.mocked(apiClient.put).mockRejectedValueOnce(Object.assign(new Error(refusal), {
    response: { status: 403, data: { error: refusal } },
  }));
  await apply(refusal);
  expect(screen.getByText(refusal)).toBeTruthy();
  expect(screen.queryByRole('button', { name: 'Перенести данные' })).toBeNull();
  expect(apiClient.post).not.toHaveBeenCalledWith(migrationUrl, expect.anything());

  await apply();
  expect(apiClient.put).toHaveBeenLastCalledWith(`/document-types/${unit.id}/schema`,
    expect.objectContaining({ fieldKeyRenames: [{ oldKey, newKey }] }));
  fireEvent.click(screen.getByRole('button', { name: 'Перенести данные' }));
  await waitFor(() => expect(apiClient.post).toHaveBeenCalledWith(migrationUrl, { oldKey, newKey }));
});

it('сохраняет возврат защищённого поля на двух уровнях и исключение обычного поля', async () => {
  const root = type('Справочник', { fields: [
    { key: 'КлючВ1С', type: 'string', locked: true, origin: 'module' },
    { key: 'Артикул', type: 'string', origin: 'module' },
    { key: 'Заметка', type: 'string' },
  ] });
  const protectedInheritedFieldKeys = ['КлючВ1С', 'Артикул'];
  const parent = type('Родитель', { fields: [], excludedFields: ['КлючВ1С'] }, {
    parentId: root.id, protectedInheritedFieldKeys,
  });
  const child = type('Подтип', { fields: [], excludedFields: ['КлючВ1С'] }, {
    parentId: parent.id, protectedInheritedFieldKeys,
  });
  const saveParent = openEditor(parent, [root]);
  expect(inclusion('КлючВ1С').getAttribute('aria-disabled')).toBeNull();
  fireEvent.click(inclusion('КлючВ1С'));
  const restored = await saveParent();
  expect(restored.excludedFields ?? []).toEqual([]);
  cleanup();

  const save = openEditor(child, [root, { ...parent, schema: { ...restored } }]);
  expect(inclusion('Артикул').getAttribute('aria-disabled')).toBe('true');
  fireEvent.click(inclusion('Артикул'));
  expect(inclusion('Артикул').getAttribute('aria-checked')).toBe('true');
  expect(inclusion('КлючВ1С').getAttribute('aria-disabled')).toBeNull();
  fireEvent.click(inclusion('КлючВ1С'));
  expect(inclusion('КлючВ1С').getAttribute('aria-disabled')).toBe('true');
  fireEvent.click(inclusion('Заметка'));
  expect((await save()).excludedFields).toEqual(['Заметка']);
});

it('сохраняет исключение и возврат запертой учётной записи в подтипе сотрудника', async () => {
  const employee = type('Сотрудник', { fields: [{ key: 'УчётнаяЗапись', type: 'string', locked: true, origin: 'module' }] });
  const child = type('Подтип', { fields: [] }, { parentId: employee.id, protectedInheritedFieldKeys: [] });
  const save = openEditor(child, [employee]);
  const account = inclusion('УчётнаяЗапись');
  expect(account.getAttribute('aria-disabled')).toBeNull();
  fireEvent.click(account);
  expect((await save()).excludedFields).toEqual(['УчётнаяЗапись']);
  fireEvent.click(account);
  expect((await save()).excludedFields ?? []).toEqual([]);
});

it.each([false, true])('сохраняет прежний локальный артикул при возврате ключа 1С, если родитель исключил артикул: %s',
  async parentExcludedArticle => {
    const root = type('Справочник', { fields: [
      { key: 'КлючВ1С', type: 'string', locked: true, origin: 'module' },
      { key: 'Артикул', type: 'string', origin: 'module' },
    ] });
    const protectedInheritedFieldKeys = ['КлючВ1С', 'Артикул'];
    const parent = type('Родитель', { fields: [], excludedFields: parentExcludedArticle ? ['Артикул'] : [] }, {
      parentId: root.id, protectedInheritedFieldKeys,
    });
    const article = { key: 'Артикул', type: 'string', title: 'Старый артикул', legacySetting: 'сохранить' };
    const child = type('Подтип', { fields: [article], excludedFields: ['КлючВ1С'] }, {
      parentId: parent.id, protectedInheritedFieldKeys,
    });
    const save = openEditor(child, [root, parent]);
    fireEvent.click(inclusion('КлючВ1С'));
    const saved = await save();
    expect(saved.fields).toEqual([article]);
    expect(saved.excludedFields ?? []).toEqual([]);

    fireEvent.click(screen.getByRole('button', { name: /Старый артикул/ }));
    fireEvent.change(screen.getByRole('textbox', { name: 'Название' }), { target: { value: 'Другой артикул' } });
    await expect(save()).rejects.toThrow(/Артикул.*родительском типе/);
    expect(apiClient.put).toHaveBeenCalledTimes(1);

    fireEvent.click(screen.getByRole('button', { name: 'Удалить поле «Другой артикул»' }));
    expect((await save()).fields).toEqual([]);
  });

it('сохраняет точное числовое умолчание старого артикула при возврате ключа 1С', async () => {
  const root = type('Справочник', { fields: [
    { key: 'КлючВ1С', type: 'string', locked: true, origin: 'module' },
    { key: 'Артикул', type: 'string', origin: 'module' },
  ] });
  const article = '{"key":"Артикул","type":"number","title":"Старый артикул","defaultValue":9007199254740993}';
  const local = '{"key":"Комментарий","title":"Комментарий","type":"string","required":false}';
  const wireSchema = `{"fields":[${local},${article}],"excludedFields":["КлючВ1С"]}`;
  const child = type('Подтип', JSON.parse(wireSchema), {
    parentId: root.id,
    protectedInheritedFieldKeys: ['КлючВ1С', 'Артикул'],
    protectedLocalFieldJson: { 1: article },
  });
  const save = openEditor(child, [root]);
  fireEvent.click(inclusion('КлючВ1С'));
  expect((await save()).excludedFields ?? []).toEqual([]);

  const exact = `{"fields":[${local},${article}]}`;
  expect(apiClient.post).toHaveBeenCalledWith('/document-types/Подтип/identity-impact', { schema: exact });
  expect(apiClient.put).toHaveBeenCalledWith('/document-types/Подтип/schema', { schema: exact, fieldKeyRenames: undefined });
});

function mockNomenclatureRole() {
  const tag = 'role.nomenclature';
  vi.mocked(apiClient.get).mockImplementation(async url => ({ data: url === '/tags'
    ? [{ code: tag, label: 'Номенклатура', scope: 'Type', appliesTo: ['Composite'] }]
    : [] }));
  return tag;
}

it.each(['role.nomenclature', 'role.nomenclature:1'])('не даёт снять сохранённую роль %s', async savedTag => {
  const tag = mockNomenclatureRole();
  openEditor(type('Справочник', { fields: [], tags: [savedTag] }, { protectedTypeTags: [tag] }), []);
  fireEvent.click(await screen.findByRole('button', { name: /Функциональные тэги типа/ }));
  const role = await screen.findByRole('button', { name: 'Номенклатура' });
  expect(role.getAttribute('aria-disabled')).toBe('true');
  expect(role.getAttribute('aria-pressed')).toBe('true');
});

it.each(['role.nomenclature', 'role.nomenclature:1'])('снимает ошибочную роль %s у сотрудника', async savedTag => {
  mockNomenclatureRole();
  const save = openEditor(type('Сотрудник', { fields: [], tags: [savedTag] }, { editLevel: 'Extendable' }), []);
  fireEvent.click(await screen.findByRole('button', { name: /Функциональные тэги типа/ }));
  const role = await screen.findByRole('button', { name: 'Номенклатура' });
  expect(role.getAttribute('aria-disabled')).toBeNull();
  expect(role.getAttribute('aria-pressed')).toBe('true');
  fireEvent.click(role);
  expect((await save()).tags ?? []).toEqual([]);
});
