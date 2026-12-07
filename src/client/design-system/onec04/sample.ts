export const branches = [
  'Материалы',
  'Материалы / Кабели',
  'Материалы / Монтаж',
  'Оборудование',
  'Оборудование / Щиты',
  'Оборудование / Автоматика',
];

type SourceState = 'marked' | 'missing' | 'folder';

export interface Position {
  code: string;
  name: string;
  unit: string;
  path?: string;
  state?: SourceState;
}

interface Target {
  id: string;
  name: string;
  article: string;
  unit: string;
  type: string;
  archived?: boolean;
}

export const positions: Position[] = [
  { code: 'УНФ-0042', name: 'Кабель ВВГнг 3×2,5', unit: 'м', path: branches[1] },
  { code: 'УНФ-0088', name: 'Кабель ВВГнг 3×2,5', unit: 'бухта', path: branches[1] },
  { code: 'УНФ-0136', name: 'Кабель ВВГнг 5×4', unit: 'м', path: branches[1] },
  { code: 'УНФ-0240', name: 'Труба гофрированная Ø 20', unit: 'м', path: branches[2] },
  { code: 'УНФ-0258', name: 'Лоток перфорированный 100×50', unit: 'шт', path: branches[2] },
  { code: 'УНФ-0311', name: 'Шкаф навесной 600×400', unit: 'шт', path: branches[4] },
  { code: 'УНФ-0369', name: 'Автоматический выключатель C16', unit: 'шт', path: branches[5], state: 'marked' },
  { code: 'УНФ-0415', name: 'Клеммы', unit: '—', path: branches[5], state: 'folder' },
  { code: 'УНФ-0501', name: 'Реле контроля напряжения', unit: 'шт' },
  { code: 'УНФ-0125', name: 'Позиция из сохранённой связи', unit: '—', state: 'missing' },
];

export const targets: Target[] = [
  { id: '1062', name: 'Кабель ВВГнг 3×2,5', article: 'КБ-325-М', unit: 'м', type: 'Материал' },
  { id: '1294', name: 'Кабель ВВГнг 3×2,5', article: 'КБ-325-100', unit: 'бухта', type: 'Материал' },
  { id: '1840', name: 'Кабель ВВГнг 5×4', article: 'КБ-54', unit: 'м', type: 'Материал' },
  { id: '2171', name: 'Труба гофрированная Ø 20', article: 'ТГ-20', unit: 'м', type: 'Материал' },
  { id: '2203', name: 'Лоток перфорированный 100×50', article: 'ЛП-100', unit: 'шт', type: 'Материал' },
  { id: '2752', name: 'Шкаф навесной 600×400', article: 'ШН-6040', unit: 'шт', type: 'Оборудование' },
  { id: '3008', name: 'Автоматический выключатель C16', article: 'ВА-C16', unit: 'шт', type: 'Оборудование' },
  { id: '3410', name: 'Реле контроля напряжения', article: 'РКН-01', unit: 'шт', type: 'Оборудование' },
  { id: '4015', name: 'Клемма проходная', article: 'КЛ-04', unit: 'шт', type: 'Материал' },
  { id: '4720', name: 'Кабель ВВГнг 4×1,5', article: 'КБ-415', unit: 'м', type: 'Материал', archived: true },
];

export type Links = Record<string, string>;
export const initialLinks: Links = {
  'УНФ-0136': '1840', 'УНФ-0258': '2203', 'УНФ-0311': '2752',
  'УНФ-0369': '3008', 'УНФ-0415': '4015', 'УНФ-0125': '4720',
};
export const sourceReasons = {
  marked: 'Отмечена на удаление', missing: 'Нет в текущем снимке', folder: 'Позиция стала папкой',
};

export function describe(position: Position, targetId: string | undefined, catalog: boolean) {
  const target = targets.find(item => item.id === targetId);
  const localProblem = targetId && (!catalog || !target) ? 'Карточка недоступна'
    : target?.archived ? 'Карточка в архиве' : '';
  return {
    target: catalog ? target : undefined,
    localProblem,
    sourceProblem: position.state ? sourceReasons[position.state] : '',
    status: position.state || localProblem ? 'Требует разбора' : targetId ? 'Связано' : 'Без связи',
  };
}
