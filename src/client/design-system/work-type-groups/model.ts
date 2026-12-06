export interface Group {
  id: string;
  name: string;
  parent: string | null;
  archived?: boolean;
}

export interface WorkType {
  id: string;
  code: string;
  name: string;
  unit: string;
  groups: string[];
}

export const initialGroups: Group[] = [
  { id: 'electric', name: 'Электромонтаж', parent: null },
  { id: 'supply', name: 'Силовые сети', parent: 'electric' },
  { id: 'ecable', name: 'Кабельные трассы', parent: 'supply' },
  { id: 'light', name: 'Освещение', parent: 'electric' },
  { id: 'low', name: 'Слаботочные системы', parent: null },
  { id: 'lcable', name: 'Кабельные трассы', parent: 'low' },
  { id: 'fire', name: 'Пожарная автоматика', parent: 'low' },
  { id: 'external', name: 'Наружные сети', parent: null },
  { id: 'yard', name: 'Дворовые проезды', parent: 'external' },
];

export const initialRows: WorkType[] = [
  { id: 'cable', code: 'ЭМ-01', name: 'Прокладка кабеля в лотке', unit: 'м', groups: ['ecable', 'lcable'] },
  { id: 'tube', code: 'ЭМ-02', name: 'Монтаж защитной трубы', unit: 'м', groups: ['supply'] },
  { id: 'panel', code: 'ЭМ-03', name: 'Монтаж распределительного щита', unit: 'шт', groups: ['supply'] },
  { id: 'light', code: 'ЭМ-04', name: 'Монтаж светильника', unit: 'шт', groups: ['light'] },
  { id: 'sensor', code: 'СС-01', name: 'Установка пожарного извещателя', unit: 'шт', groups: ['fire'] },
  { id: 'pulling', code: 'СС-02', name: 'Протяжка кабеля в гофре', unit: 'м', groups: ['lcable'] },
  { id: 'trays', code: 'ЭМ-05', name: 'Монтаж перфорированного кабельного лотка', unit: 'м', groups: ['ecable'] },
  { id: 'channel', code: 'НС-02', name: 'Укладка защитных каналов', unit: 'м', groups: ['yard'] },
  { id: 'lab', code: 'ПНР-01', name: 'Испытание изоляции', unit: 'точка', groups: [] },
  { id: 'labels', code: 'ЭМ-11', name: 'Маркировка кабельных линий', unit: 'шт', groups: [] },
];

export function groupPath(groups: Group[], id: string): string[] {
  const group = groups.find(item => item.id === id);
  return group ? [...(group.parent ? groupPath(groups, group.parent) : []), group.name] : [];
}

export function inBranch(groups: Group[], id: string, branch: string): boolean {
  const group = groups.find(item => item.id === id);
  return id === branch || !!group?.parent && inBranch(groups, group.parent, branch);
}
