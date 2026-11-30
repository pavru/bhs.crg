type Scenario = {
  label: string;
  lineCount: number;
  sites: string[];
  articles: string[];
  details: string[];
};

export const scenarios = {
  pair: {
    label: 'Две стройки', lineCount: 6,
    sites: ['Комарова, 36', 'Ленина, 5'], articles: [],
    details: ['Комарова, 36 / 4 этаж', 'Ленина, 5'],
  },
  sections: {
    label: 'Два раздела одной стройки', lineCount: 6,
    sites: ['Комарова, 36'], articles: [],
    details: ['Комарова, 36 / 4 этаж', 'Комарова, 36 / 5 этаж'],
  },
  mixed: {
    label: 'Длинный список и статьи', lineCount: 12,
    sites: [
      'Реконструкция распределительной подстанции на Северной набережной',
      'Комарова, 36',
      'Производственно-складской комплекс на Транспортной',
      'Ленина, 5 (2 стройки)',
    ],
    articles: ['Склад', 'Общие расходы'],
    details: [
      'Реконструкция распределительной подстанции на Северной набережной / Наружные сети',
      'Комарова, 36 / 4 этаж',
      'Комарова, 36 / 5 этаж',
      'Производственно-складской комплекс на Транспортной',
      'Ленина, 5 (2 стройки)',
      'Вне строек · Склад',
      'Вне строек · Общие расходы',
    ],
  },
  article: {
    label: 'Весь счёт на статью', lineCount: 0,
    sites: [], articles: ['Склад'], details: ['Вне строек · Склад'],
  },
} satisfies Record<string, Scenario>;

export type ScenarioKey = keyof typeof scenarios;

export const variants = [
  { key: 'a', mark: 'А', title: 'Переносимая фраза' },
  { key: 'b', mark: 'Б', title: 'Две текстовые группы' },
  { key: 'c', mark: 'В', title: 'Список целей' },
] as const;

export type Variant = typeof variants[number]['key'];
