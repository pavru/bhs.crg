import { expect, it } from 'vitest';
import { withProtectedSchemaEdits } from './protectedSchemaEdits';

it('меняет только указанную подпись и сохраняет актуальную схему и блоки печати', () => {
  const typstRenders = [{ fnName: 'render', name: 'Шаблон', block: 'body' }];
  const source = {
    fields: [
      { key: 'tree', title: 'Дерево', moduleTitle: 'Исходная подпись', origin: 'module', referenceOnly: true },
      { key: 'parent', title: 'Переименовано в другой форме', origin: 'module' },
    ],
    groups: [{ key: 'main', title: 'Группа', fieldKeys: ['tree'] }],
    ungroupedOrder: ['parent'],
    typstRenders,
  };
  const edited = withProtectedSchemaEdits(source, new Map([['tree', 'Классификатор']]));
  expect(edited).toEqual({ ...source, fields: [{ ...source.fields[0], title: 'Классификатор' }, source.fields[1]] });
  expect(source.fields[0].title).toBe('Дерево');
  expect(withProtectedSchemaEdits(edited, new Map(), [])).toEqual({ ...edited, typstRenders: [] });
});
