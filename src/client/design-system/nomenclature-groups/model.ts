export type Variant = 'a' | 'b' | 'c';
export type Group = { id: string; name: string; parent: string };
export type Position = {
  id: string;
  name: string;
  article: string;
  unit: string;
  groups: string[];
  status?: 'archived' | 'outside';
};

export const initialGroups: Group[] = [
  { id: 'electric', name: 'Электромонтаж', parent: '' },
  { id: 'cable', name: 'Кабели и провода', parent: 'electric' },
  { id: 'fast-electric', name: 'Крепёж', parent: 'electric' },
  { id: 'lighting', name: 'Освещение', parent: 'electric' },
  { id: 'systems', name: 'Слаботочные системы', parent: '' },
  { id: 'network', name: 'Сети передачи данных', parent: 'systems' },
  { id: 'fast-systems', name: 'Крепёж', parent: 'systems' },
  { id: 'stock', name: 'Складской запас', parent: '' },
  { id: 'reserve', name: 'Резервная группа', parent: 'stock' },
];

export const initialPositions: Position[] = [
  { id: 'clamp', name: 'Скоба монтажная 16 мм', article: 'СМ-016', unit: 'шт.', groups: ['fast-electric', 'fast-systems'] },
  { id: 'power', name: 'Кабель ВВГнг(А)-LS 3 × 2,5', article: 'КБ-325', unit: 'м', groups: ['cable', 'stock'] },
  { id: 'lamp', name: 'Светильник накладной 18 Вт', article: 'СВ-018', unit: 'шт.', groups: ['lighting'] },
  { id: 'patch', name: 'Патч-корд Cat.6, 2 м', article: 'СКС-602', unit: 'шт.', groups: ['network'] },
  { id: 'sleeve', name: 'Труба гофрированная ПВХ 20 мм', article: 'ТГ-020', unit: 'м', groups: [] },
  { id: 'holder', name: 'Держатель кабеля 20 мм', article: 'ДК-020', unit: 'шт.', groups: ['fast-electric'], status: 'archived' },
  { id: 'mount', name: 'Планка монтажная 40 мм', article: 'ПМ-040', unit: 'шт.', groups: ['fast-systems'], status: 'outside' },
];

export const restriction = {
  archived: 'Позиция в архиве. Сохранённые назначения можно снять.',
  outside: 'Позиция вне семейства номенклатуры. Сохранённые назначения можно снять.',
};

export function ancestors(groups: Group[], id: string): Group[] {
  const path: Group[] = [];
  for (let group = groups.find(item => item.id === id); group;
    group = groups.find(item => item.id === group?.parent)) {
    path.unshift(group);
    if (!group.parent) break;
  }
  return path;
}

export const groupPath = (groups: Group[], id: string) => ancestors(groups, id).map(group => group.name).join(' / ');
export const within = (groups: Group[], id: string, branch: string) => ancestors(groups, id).some(group => group.id === branch);
const normalize = (text: string) => text.trim().toLocaleLowerCase('ru').replace(/\s*\/\s*/g, '/');
export const matches = (text: string, search: string) => normalize(text).includes(normalize(search));
