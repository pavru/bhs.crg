import { expect, it } from 'vitest';
import type { AccessInfo } from '@/shared/api/access';
import { buildFieldTypeOptions, fieldTypeSummary, unavailableDraftFieldType, type FieldRegistries } from './fieldTypeOptions';

it('скрывает типы выключенного модуля при выборе, сохраняя подписи записанных полей', () => {
  const access: AccessInfo = {
    permissions: [],
    modules: [{ code: 'id', title: 'Исполнительная документация', available: true }],
  };
  const registry: FieldRegistries = {
    owner: 'id', allDocTypes: [], compositeTypes: [], tagRegistry: undefined,
    primitiveTypes: [
      {
        id: 'primitive-off', name: 'Инвентарный код', code: 'inventory', module: 'work',
        baseType: 'string', constraints: {}, allowedTags: [], group: null, createdAt: '', updatedAt: '',
      },
    ],
    enumTypes: [
      { id: 'enum-off', name: 'Операции', code: 'actions', module: 'work', values: [], group: null, createdAt: '', updatedAt: '' },
      { id: 'enum-core', name: 'Виды', code: 'kinds', values: [], group: null, createdAt: '', updatedAt: '' },
      { id: 'enum-on', name: 'Статусы', code: 'status', module: 'id', values: [], group: null, createdAt: '', updatedAt: '' },
    ],
  };

  const ids = buildFieldTypeOptions(registry, access).map(type => type.id);
  expect(ids).toContain('enum::enum-on');
  expect(ids).toContain('enum::enum-core');
  const core = { ...registry, owner: 'core' };
  const coreIds = buildFieldTypeOptions(core, access).map(type => type.id);
  expect(coreIds).not.toContain('enum::enum-on');
  expect(coreIds).toContain('enum::enum-core');
  const draft = { key: 'status', title: 'Статус', required: false, type: 'enum' as const, typeId: 'enum-on' };
  expect(unavailableDraftFieldType([draft], registry, access)).toBeUndefined();
  expect(unavailableDraftFieldType([draft], core, access)).toBe(draft);
  expect(fieldTypeSummary(draft, core)).toBe('Статусы');
  expect(ids).not.toContain('enum::enum-off');
  expect(ids).not.toContain('primitive::primitive-off');
  expect(fieldTypeSummary({ key: 'id', title: 'Код', required: false, type: 'primitive', typeId: 'primitive-off' }, registry)).toBe('Инвентарный код');
  expect(fieldTypeSummary({ key: 'action', title: 'Операция', required: false, type: 'enum', typeId: 'enum-off' }, registry)).toBe('Операции');
});
