import { useMutation, useQueryClient } from '@tanstack/react-query';
import { isConflict } from '@/shared/utils/apiError';
import { apiClient } from './client';
import { invalidateConstructionProgress } from './progress';
import type { PurgeHolder } from './recordPurge';

interface PlanItemCounts {
  planItems: number;
  constructions: number;
  references: number;
}

export interface WorkPlanItemPurgeOffer extends PlanItemCounts {
  holders: PurgeHolder[];
  untraceable: number;
}

export function workPlanItemPurgeOffered(e: unknown): WorkPlanItemPurgeOffer | null {
  if (!isConflict(e)) return null;
  const offer = (e as { response?: { data?: { planItemsPurge?: WorkPlanItemPurgeOffer } } }).response?.data?.planItemsPurge;
  return offer && Number.isSafeInteger(offer.planItems) && offer.planItems > 0 ? offer : null;
}

export function matchesPlanItemCount(value: string, count: number): boolean {
  const number = value.trim();
  return /^\d+$/.test(number) && Number(number) === count;
}

export function useWorkPlanItemPurge() {
  const client = useQueryClient();
  return useMutation({
    mutationFn: ({ id, planItems }: { id: string; planItems: number }) =>
      apiClient.post<PlanItemCounts>(`/common-data/${id}/plan-items/purge`, { planItems }).then(r => r.data),
    onSettled: () => invalidateConstructionProgress(client),
  });
}
