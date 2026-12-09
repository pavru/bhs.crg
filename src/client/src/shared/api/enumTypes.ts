import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiClient } from './client';
import type { FieldTypePolicy } from './fieldTypePolicy';
import { classificationTreesKey } from './classificationTrees';
/** Один вариант перечисления: хранимый код и отображаемое имя. */
export interface EnumOptionDef {
  code: string;
  label: string;
}

export interface EnumTypeDef extends FieldTypePolicy {
  supportsValueExtensions?: boolean;
  protectedValueCodes?: string[];
  usedValueCodes?: string[];
  version?: string;
  id: string;
  name: string;
  code: string;
  description?: string;
  values: EnumOptionDef[];
  group: string | null;
  createdAt: string;
  updatedAt: string;
}

const QK = 'enumTypes';

export function useListEnumTypes(enabled = true) {
  return useQuery<EnumTypeDef[]>({
    enabled,
    queryKey: [QK],
    queryFn: () => apiClient.get('/enum-types').then(r => r.data),
  });
}

interface SaveEnumTypeDto {
  name: string;
  code: string;
  description?: string;
  values: string;
}

function toDto(
  name: string,
  code: string,
  description: string | undefined,
  values: EnumOptionDef[],
): SaveEnumTypeDto {
  return { name, code, description: description || undefined, values: JSON.stringify(values) };
}

export function useCreateEnumType() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (dto: SaveEnumTypeDto) =>
      apiClient.post<EnumTypeDef>('/enum-types', dto).then(r => r.data),
    onSuccess: () => qc.invalidateQueries({ queryKey: [QK] }),
  });
}

export function useUpdateEnumType(id: string) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (dto: SaveEnumTypeDto) =>
      apiClient.put<EnumTypeDef>(`/enum-types/${id}`, dto).then(r => r.data),
    onSuccess: () => qc.invalidateQueries({ queryKey: [QK] }),
  });
}

export function useSetEnumTypeGroup() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: ({ id, group }: { id: string; group: string | null }) =>
      apiClient.put<EnumTypeDef>(`/enum-types/${id}/group`, { group }).then(r => r.data),
    onSuccess: () => qc.invalidateQueries({ queryKey: [QK] }),
  });
}

export function useDeleteEnumType() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (id: string) => apiClient.delete(`/enum-types/${id}`),
    onSuccess: () => qc.invalidateQueries({ queryKey: [QK] }),
  });
}

export { toDto as buildEnumTypeDto };

export const CLASSIFICATION_TREE_ENUM = 'classification-tree';
export const SYSTEM_CLASSIFICATION_TREES = ['nomenclature', 'work-type'] as const;

export function useChangeManagedEnumValue(id: string, isTree: boolean) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: ({ method, code, label, version }: {
      method: 'post' | 'put' | 'delete'; code: string; label?: string; version: string;
    }) => apiClient.request<EnumTypeDef>({
      method, url: `/enum-types/${id}/values`,
      headers: { 'If-Match': version },
      ...(method === 'delete' ? { params: { code } } : { data: { code, label } }),
    }).then(response => response.data),
    onSuccess: saved => {
      qc.setQueryData<EnumTypeDef[]>([QK], current => current?.map(type => type.id === saved.id ? { ...type, ...saved } : type));
      if (isTree) void qc.invalidateQueries({ queryKey: classificationTreesKey });
    },
    onSettled: () => qc.invalidateQueries({ queryKey: [QK] }),
  });
}
