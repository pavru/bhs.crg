export const source = {
  code: 'ФЕР46-08-012-01',
  name: 'Установка анкеров в отверстия глубиной 100 мм с применением составов на цементно-эпоксидной основе',
  quantity: '0,1',
  unit: '100 шт',
};

export const types = [
  { id: 'anchor', code: '123', name: 'Установка разрезных анкеров с контролем глубины и момента затяжки', unit: 'шт', group: 'Монтаж' },
  { id: 'profile', code: '205', name: 'Подготовка и монтаж вспомогательного оцинкованного профиля по месту', unit: 'м', group: 'Монтаж' },
  { id: 'check', code: '315', name: 'Контроль геометрии и положения крепёжных элементов', unit: 'компл.', group: 'Контроль' },
];

export type WorkType = typeof types[number];
export type Scenario = 'single' | 'suggested' | 'error' | 'conflict';
export type Assignment = {
  key: number;
  type: string;
  mode: 'factor' | 'explicit';
  primary: boolean;
  factor: string;
  volume: string;
};

export function assignment(key: number, type = '', primary = false): Assignment {
  return { key, type, mode: 'factor', primary, factor: '', volume: '' };
}

export function initialAssignments(scenario: Scenario): Assignment[] {
  const anchor = assignment(1, 'anchor', true);
  if (scenario === 'single') return [anchor];
  const profile: Assignment = { ...assignment(2, 'profile'), mode: 'explicit', volume: scenario === 'error' ? '' : '4,25' };
  return [anchor, profile];
}

export function caption(type: WorkType) {
  return [type.code, type.name].filter(Boolean).join(' ');
}

export function suggestedFactor(type: WorkType) {
  return type.unit === source.unit ? '1' : type.unit === 'шт' ? '100' : '';
}

export function preview(row: Assignment, target: WorkType | undefined): { value: string; error?: string } {
  if (!target) return { value: '', error: 'Выберите вид работы.' };
  const entry = row.mode === 'explicit' ? row.volume : row.factor.trim() || suggestedFactor(target);
  const match = /^(\d+)(?:[.,](\d{1,6}))?$/.exec(entry.trim());
  if (!match) {
    return { value: '', error: row.mode === 'explicit'
      ? 'Введите объём работы. Ноль можно указать явно.'
      : 'Введите коэффициент пересчёта больше нуля.' };
  }
  const whole = BigInt(match[1]);
  const fraction = BigInt((match[2] ?? '').padEnd(6, '0'));
  const million = 1_000_000n;
  const amount = whole * million + fraction;
  if (whole >= 1_000_000_000_000n || row.mode === 'factor' && amount === 0n) {
    return { value: '', error: 'Допустимо до 12 целых и 6 дробных знаков. Коэффициент должен быть больше нуля.' };
  }

  // Данные макета: исходная величина 0,1. Результат в миллионных долях с округлением.
  const quantity = row.mode === 'factor' ? (amount + 5n) / 10n : amount;
  const decimal = String(quantity % million).padStart(6, '0').replace(/0+$/, '');
  const integer = new Intl.NumberFormat('ru-RU').format(quantity / million);
  return { value: decimal ? `${integer},${decimal}` : integer };
}
