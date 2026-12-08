export type Variant = 'a' | 'b' | 'c';
export type Role = 'reader' | 'editor' | 'work-editor';
export type Category = 'group' | 'test' | 'work' | 'material';
export type RecordEntry = {
  id: string;
  type: Category;
  name: string;
  tree: string;
  parent: string;
  note?: string;
  archived?: boolean;
};

export const typeLabels: Record<Category, string> = {
  group: 'Группа',
  test: 'Группа тестов',
  work: 'Вид работы',
  material: 'Номенклатура',
};

export const trees = [
  { id: 'work', label: 'Виды работ' },
  { id: 'materials', label: 'Номенклатура' },
  { id: 'storage', label: 'Места хранения' },
];

export const initialEntries: RecordEntry[] = [
  { id: 'electric', type: 'group', name: 'Электромонтаж', tree: 'work', parent: '' },
  { id: 'route', type: 'group', name: 'Кабельные трассы', tree: 'work', parent: 'electric' },
  { id: 'materials', type: 'group', name: 'Кабельная продукция', tree: 'materials', parent: '' },
  { id: 'copper', type: 'group', name: 'Силовые кабели', tree: 'materials', parent: 'materials' },
  { id: 'depot', type: 'group', name: 'Центральный склад', tree: 'storage', parent: '' },
  { id: 'rack', type: 'group', name: 'Стеллаж А', tree: 'storage', parent: 'depot' },
  { id: 'old', type: 'group', name: 'Старый стеллаж', tree: 'storage', parent: 'depot', archived: true },
  { id: 'test', type: 'test', name: 'Приёмочные испытания', tree: '', parent: '', note: 'Проверка изоляции и цепей защиты' },
  { id: 'work', type: 'work', name: 'Прокладка кабеля', tree: '', parent: '' },
  { id: 'cable', type: 'material', name: 'Кабель ВВГнг 3×2,5', tree: '', parent: '' },
];

export function newEntry(type: Category, tree = ''): RecordEntry {
  return { id: '', type, name: '', tree, parent: '' };
}

export function treeName(id: string) {
  return trees.find(tree => tree.id === id)?.label ?? 'Дерево недоступно';
}

export function writableTrees(role: Role) {
  return trees.filter(tree => role === 'editor' || role === 'work-editor' && tree.id === 'work');
}

export function canEdit(role: Role, entry: RecordEntry) {
  if (entry.archived || role === 'reader') return false;
  return entry.type === 'group'
    ? writableTrees(role).some(tree => tree.id === entry.tree)
    : role === 'editor';
}

export function path(entry: RecordEntry, entries: RecordEntry[]): string {
  const parent = entries.find(candidate => candidate.id === entry.parent);
  return parent ? path(parent, entries) + ' / ' + entry.name : entry.name;
}

export function parentOptions(entry: RecordEntry, entries: RecordEntry[]) {
  function isDescendant(candidate: RecordEntry): boolean {
    if (candidate.id === entry.id) return true;
    const parent = entries.find(item => item.id === candidate.parent);
    return parent ? isDescendant(parent) : false;
  }
  return entries.filter(item => item.type === 'group' && item.tree === entry.tree && !item.archived && !isDescendant(item));
}
