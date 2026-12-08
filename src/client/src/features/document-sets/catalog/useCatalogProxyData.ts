import { useQuery } from '@tanstack/react-query';
import { isAxiosError } from 'axios';
import { apiClient } from '@/shared/api/client';
import type { CommonDataEntry } from '@/shared/api/types';
import { catalogBaseId, mergeCatalogBaseData } from './catalogBaseData';

export function useCatalogProxyData(record: CommonDataEntry | undefined, allowsProxy: boolean) {
  const baseId = allowsProxy && record?.scope === 'System' ? catalogBaseId(record.data) : undefined;
  return useQuery({
    queryKey: ['common-data', 'proxy-basis', record?.id, record?.compositeTypeId, baseId],
    enabled: !!baseId,
    queryFn: async ({ signal }) => {
      if (!record || !baseId) return {};
      const seen = new Set([record.id.toLowerCase()]);
      const layers: Record<string, unknown>[] = [];
      // Тот же системный скоп и тип, из которых обычная форма выбирает цель прокси.
      // Читаем по id, чтобы для унаследованного предпросмотра получить полные значения вложений.
      for (let id: string | undefined = baseId; id && !seen.has(id.toLowerCase());) {
        seen.add(id.toLowerCase());
        const basis = await readBasis(id, signal);
        if (!basis || basis.scope !== 'System' || basis.compositeTypeId !== record.compositeTypeId) break;
        layers.push(basis.data);
        id = catalogBaseId(basis.data);
      }
      return mergeCatalogBaseData(layers);
    },
  });
}

async function readBasis(id: string, signal: AbortSignal): Promise<CommonDataEntry | undefined> {
  try {
    const response = await apiClient.get<CommonDataEntry>(`/common-data/${encodeURIComponent(id)}`, { signal });
    return response.data;
  } catch (error) {
    if (isAxiosError(error) && (error.response?.status === 403 || error.response?.status === 404)) return undefined;
    throw error;
  }
}
