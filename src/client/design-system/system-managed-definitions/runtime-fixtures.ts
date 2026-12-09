import type { EnumTypeDef } from '@/shared/api/enumTypes';
import type { CoverageGroup, CoverageRow } from '@/shared/api/fieldMapping';
import type { SchemaDefinition, SchemaField } from '@/shared/api/schema';
import type { TagDefinition } from '@/shared/api/tags';
import type { DataSetBindingTemplate, DocumentType, PrimitiveTypeDef } from '@/shared/api/types';

export const definitionIds = {
  group: 'ef7f892e-efb8-4cf5-9a9e-c54fa420a2f9',
  ordinary: 'equipment-set',
  parent: 'equipment-base',
  estimate: 'estimate-row',
  tree: '86e53bd7-d606-41f0-bf95-c7cd41d80b0e',
  money: 'currency-marker',
  document: 'inspection-act',
  enum: 'equipment-condition',
  primitive: 'equipment-mark',
  spare: 'spare-part',
};

export const fixtureTime = '2026-12-09T00:00:00Z';

export function definitionActions(type: DocumentType, writable: boolean): NonNullable<DocumentType['definitionActions']> {
  return {
    editMetadata: writable && !type.isSystemManaged, delete: writable && !type.isSystemManaged,
    editSchema: writable && type.editLevel !== 'Closed', editFieldTitles: writable,
    editPrint: writable, duplicate: writable,
  };
}

const field = (key: string, title: string, settings: Partial<SchemaField> = {}): SchemaField =>
  ({ key, title, type: 'string', required: false, ...settings });

function documentType(id: string, name: string, code: string, schema: SchemaDefinition, settings: Partial<DocumentType> = {}): DocumentType {
  return {
    id, name, code, schema: { ...schema }, kind: 'Composite', module: 'core', editLevel: 'Open',
    parentId: null, group: null, isAbstract: false, allowsProxy: false, storage: 'SharedObject',
    visibility: 'Shared', readChannels: [], pluginBindings: {}, createdAt: fixtureTime, updatedAt: fixtureTime,
    ...settings,
  };
}

export function newDefinitionFixtures() {
  const documentTypes = [
    documentType(definitionIds.group, 'Группа', 'ГруппаКлассификации', {
      fields: [
        field('Дерево', 'Дерево', { type: 'enum', typeId: definitionIds.tree, required: true, origin: 'module', moduleTitle: 'Дерево', tags: ['demo.group.tree'] }),
        field('Родитель', 'Родитель', { type: 'complex', typeId: definitionIds.group, origin: 'module', moduleTitle: 'Родитель' }),
      ],
      groups: [{ key: 'classification', title: 'Классификация', fieldKeys: ['Дерево', 'Родитель'] }],
      tags: ['demo.group.directory'],
    }, { group: 'Системные', editLevel: 'Closed', isSystemManaged: true }),
    documentType(definitionIds.parent, 'Оборудование', 'Оборудование', {
      fields: [
        field('Название', 'Наименование', { required: true }),
        field('Производитель', 'Производитель'),
      ],
    }, { group: 'Мои справочники', isAbstract: true }),
    documentType(definitionIds.ordinary, 'Комплект оборудования', 'КомплектОборудования', {
      fields: [
        field('Маркировка', 'Маркировка', { type: 'primitive', typeId: definitionIds.primitive, tags: ['demo.equipment.marking'] }),
        field('Состояние', 'Состояние', { type: 'enum', typeId: definitionIds.enum }),
        field('Количество', 'Количество', { type: 'number', defaultValue: 1 }),
        field('Примечание', 'Примечание', { type: 'text' }),
        field('ИнвентарныйНомер', 'Инвентарный номер'),
      ],
      groups: [
        { key: 'identification', title: 'Идентификация', fieldKeys: ['Название', 'Маркировка', 'Производитель'] },
        { key: 'composition', title: 'Комплектация', fieldKeys: ['Количество', 'Состояние'] },
      ],
      ungroupedOrder: ['ИнвентарныйНомер', 'Примечание'],
      help: 'Укажите маркировку, количество и состояние комплекта.',
      tags: ['demo.equipment.directory'],
    }, { group: 'Мои справочники', parentId: definitionIds.parent }),
    documentType(definitionIds.estimate, 'Позиция сметы', 'ПозицияСметы', {
      fields: [
        field('Обоснование', 'Обоснование'),
        field('НормативнаяБаза', 'Нормативная база'),
        field('ПримечаниеЗаказчика', 'Примечание заказчика', { type: 'text' }),
      ],
      groups: [
        { key: 'estimate-source', title: 'Сметное обоснование', fieldKeys: ['Обоснование', 'НормативнаяБаза'] },
        { key: 'customer', title: 'Данные заказчика', fieldKeys: ['ПримечаниеЗаказчика'] },
      ],
    }, { group: 'Планирование', module: 'plan', storage: 'ModuleTable', isSystemManaged: true }),
    documentType(definitionIds.document, 'Акт осмотра оборудования', 'АктОсмотраОборудования', {
      fields: [
        field('ДатаОсмотра', 'Дата осмотра', { type: 'date', required: true }),
        field('МестоОсмотра', 'Место осмотра'),
        field('Результат', 'Результат осмотра', { type: 'text' }),
      ],
      groups: [
        { key: 'inspection-info', title: 'Общие сведения', fieldKeys: ['ДатаОсмотра', 'МестоОсмотра'] },
        { key: 'findings', title: 'Результаты', fieldKeys: ['Результат'] },
      ],
    }, { group: 'Контроль качества', kind: 'Document' }),
    documentType(definitionIds.spare, 'Запасная часть', 'ЗапаснаяЧасть', {
      fields: [field('Артикул', 'Артикул'), field('Описание', 'Описание', { type: 'text' })],
    }, { group: 'Мои справочники' }),
  ];
  const policy = { module: 'core', group: 'Мои справочники', createdAt: fixtureTime, updatedAt: fixtureTime, editLevel: 'Open' as const };
  const primitiveTypes: PrimitiveTypeDef[] = [
    { ...policy, id: definitionIds.primitive, name: 'Маркировка оборудования', code: 'equipment-mark', baseType: 'string',
      description: 'Проверяет длину маркировки.', constraints: { minLength: 2, maxLength: 24 }, allowedTags: ['demo.equipment.marking'] },
    { ...policy, id: definitionIds.money, name: 'Метка валюты', code: 'CurrencyMarker', module: 'costs', group: 'Финансовые',
      editLevel: 'Closed', isSystemManaged: true, definitionEditable: false, baseType: 'string',
      description: 'Трёхбуквенная метка валюты.', constraints: { minLength: 3, maxLength: 3, pattern: '^[A-Z]{3}$' }, allowedTags: [] },
  ];
  const enumTypes: EnumTypeDef[] = [
    { ...policy, id: definitionIds.enum, name: 'Состояние оборудования', code: 'equipment-condition',
      values: [{ code: 'ready', label: 'Готово' }, { code: 'review', label: 'На проверке' }, { code: 'repair', label: 'В ремонте' }] },
    { ...policy, id: definitionIds.tree, name: 'Дерево групп', code: 'classification-tree', version: '4', group: 'Системные',
      editLevel: 'Extendable', isSystemManaged: true, definitionEditable: false, supportsValueExtensions: true,
      protectedValueCodes: ['nomenclature', 'work-type'], usedValueCodes: ['nomenclature', 'supply-stage'],
      values: [
        { code: 'nomenclature', label: 'Номенклатура' },
        { code: 'work-type', label: 'Вид работ' },
        { code: 'supply-stage', label: 'Этап поставки' },
        { code: 'placement', label: 'Размещение' },
      ] },
  ];
  const templates: DataSetBindingTemplate[] = [];
  return { documentTypes, primitiveTypes, enumTypes, templates };
}

const mappingRoles = {
  group: 'demo.group.directory', equipment: 'demo.equipment.directory', spare: 'demo.spare.directory',
};

function mappingGroup(
  definitions: DocumentType[], role: string, label: string, fieldTag: string, fieldLabel: string, kinds: string[],
): CoverageGroup {
  const type = definitions.find(definition => (definition.schema.tags as string[] | undefined)?.includes(role));
  const fields: CoverageRow['fields'] = type ? (type.schema.fields as SchemaField[] ?? []).map(item => ({
    key: item.key, title: item.title, type: item.type, declaredIn: type, fits: kinds.includes(item.type),
    tagged: item.tags?.includes(fieldTag) ?? false, tagEditable: type.definitionActions?.editSchema === true,
  })) : [];
  const bound = fields.find(item => item.tagged);
  return {
    role, label, purpose: 'Определяет справочник модуля', withoutIt: 'На макете можно назначить подходящий составной тип.',
    type: type ?? null, candidates: type ? [] : definitions.filter(item => item.kind === 'Composite'
      && !item.isAbstract && item.editLevel !== 'Closed' && item.storage !== 'ModuleTable'
      && !(item.schema.tags as string[] | undefined)?.some(tag => Object.values(mappingRoles).includes(tag))),
    state: type ? 'mapped' : 'absent', reason: null,
    rows: type ? [{
      tag: fieldTag, label: fieldLabel, description: fieldLabel, required: true, withoutIt: '',
      state: bound ? 'mapped' : 'absent', fault: bound ? 'None' : 'Absent', reason: null,
      key: bound?.key ?? null, kinds, fields,
    }] : [],
  };
}

export function definitionMapping(definitions: DocumentType[]) {
  const groups = [
    mappingGroup(definitions, mappingRoles.group, 'Классификация', 'demo.group.tree', 'Код дерева', ['enum']),
    mappingGroup(definitions, mappingRoles.equipment, 'Комплекты оборудования', 'demo.equipment.marking', 'Маркировка', ['string', 'primitive']),
    mappingGroup(definitions, mappingRoles.spare, 'Запасные части', 'demo.spare.code', 'Код запасной части', ['string']),
  ];
  return { modules: [{
    code: 'core', title: 'Ядро', total: groups.length, unmet: groups.filter(group => group.state !== 'mapped').length, notWorking: [], groups,
  }] };
}

function tag(code: string, label: string, scope: TagDefinition['scope'], appliesTo: string[], role?: string): TagDefinition {
  return { code, label, scope, appliesTo, role, description: label, owner: 'core', group: 'Макет', multiple: false, directory: scope === 'Type' };
}

export const fixtureTags = [
  tag(mappingRoles.group, 'Классификация', 'Type', ['Composite']),
  tag(mappingRoles.equipment, 'Комплекты оборудования', 'Type', ['Composite']),
  tag(mappingRoles.spare, 'Запасные части', 'Type', ['Composite']),
  tag('demo.group.tree', 'Код дерева', 'Field', ['enum'], mappingRoles.group),
  tag('demo.equipment.marking', 'Маркировка', 'Field', ['string', 'primitive'], mappingRoles.equipment),
  tag('demo.spare.code', 'Код запасной части', 'Field', ['string'], mappingRoles.spare),
];
