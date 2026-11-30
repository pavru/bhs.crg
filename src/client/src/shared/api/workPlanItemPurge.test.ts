import { describe, expect, it } from 'vitest';
import { matchesPlanItemCount, workPlanItemPurgeOffered } from './workPlanItemPurge';

describe('подтверждение удаления позиций перечня', () => {
  it('проверяет число позиций после пересчёта', () => {
    expect(matchesPlanItemCount(' 4 ', 4)).toBe(true);
    expect(matchesPlanItemCount('4', 5)).toBe(false);
    for (const input of ['', '4.0', '4e0', '-4', '4 ссылки']) {
      expect(matchesPlanItemCount(input, 4)).toBe(false);
    }
  });

  it('сохраняет отдельный подсчёт строек и ноль теряемых ссылок', () => {
    const planItemsPurge = { planItems: 4, constructions: 2, references: 0, holders: [], untraceable: 0 };
    const response = { status: 409, data: { planItemsPurge } };
    expect(workPlanItemPurgeOffered({ response })).toEqual(planItemsPurge);
    expect(workPlanItemPurgeOffered({ response: { ...response, status: 403 } })).toBeNull();
    expect(workPlanItemPurgeOffered({ response: { ...response, data: { planItemsPurge: null } } })).toBeNull();
    expect(workPlanItemPurgeOffered({
      response: { ...response, data: { planItemsPurge: { ...planItemsPurge, planItems: 0 } } },
    })).toBeNull();
  });
});
