export type Source = 'standalone' | 'embedded';

export interface Occurrence {
  id: string;
  source: Source;
  section: string;
  row: string;
  rowName: string;
  code: string;
  quantity: number;
  target: string;
}

export interface MaterialGroup {
  id: string;
  name: string;
  unit: string;
  occurrences: Occurrence[];
}

export const sourceLabels = { standalone: 'Самостоятельная строка', embedded: 'Ресурс расценки' };
export const statusLabels = { unmatched: 'Без привязки', partial: 'Частично', matched: 'Сопоставлено', mixed: 'Конфликт' };
export const catalog = [
  'Кабель ВВГнг(А)-LS 3×2,5',
  'Кабель ВВГнг(А)-LS 3×2,5, бухта',
  'Кабель ВВГнг(А)-LS 3×1,5',
  'Труба гофрированная ПВХ 20 мм',
  'Лоток перфорированный 100×50',
  'Клемма соединительная 3-контактная',
  'Материал общего назначения',
];
const numberFormat = new Intl.NumberFormat('ru-RU');
export const quantity = (amount: number, unit: string) => `${numberFormat.format(amount)} ${unit}`;
export const total = (occurrences: Occurrence[]) => occurrences.reduce((sum, item) => sum + item.quantity, 0);

export function statusOf(occurrences: Occurrence[]): keyof typeof statusLabels {
  const targets = new Set(occurrences.map(item => item.target));
  if (targets.size === 1 && targets.has('')) return 'unmatched';
  const empty = targets.delete('');
  return targets.size > 1 ? 'mixed' : empty ? 'partial' : 'matched';
}

const sections = ['Силовые сети', 'Освещение', 'Слаботочные системы'];
const codes = ['01.7.01.01-0054', 'ТЦ_26.12.26-004', '01.7.01.01-0221'];
export const sampleGroups: MaterialGroup[] = [
  {
    id: 'cable', name: catalog[0], unit: 'м',
    occurrences: Array.from({ length: 24 }, (_, i) => {
      const row = String(12 + i * 4);
      const source = i % 4 === 1 ? 'standalone' : 'embedded';
      return {
        id: `cable-${i}`, source, row, section: sections[i % sections.length],
        rowName: source === 'standalone' ? catalog[0] : 'Прокладка кабеля в защитной трубе',
        code: codes[i % codes.length], quantity: 18 + i * 2.5,
        target: i % 5 === 1 ? catalog[1] : catalog[0],
      };
    }),
  },
  ...Array.from({ length: 67 }, (_, i) => {
    const item = catalog[2 + i % (catalog.length - 2)];
    const name = i < 5 ? item : `${item} · тип ${i + 1}`;
    return {
      id: `group-${i}`, name, unit: i % 3 === 0 ? 'м' : 'шт',
      occurrences: Array.from({ length: 1 + i % 4 }, (_, j): Occurrence => ({
        id: `item-${i}-${j}`, source: j % 2 === 0 ? 'embedded' : 'standalone',
        section: sections[(i + j) % sections.length], row: String(121 + i * 8 + j),
        rowName: j % 2 === 0 ? 'Монтаж и крепление кабельной трассы' : name,
        code: `01.7.02.${String(i + 1).padStart(3, '0')}`, quantity: 4 + i + j * 2,
        target: i % 3 === 0 || i % 4 === 0 && j === 0 ? '' : item,
      })),
    };
  }),
];
