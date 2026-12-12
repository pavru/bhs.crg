import { useQuery } from '@tanstack/react-query';
import { apiClient } from './client';

const path = '/onec/nomenclature/settings';
export const onecSettingsKey = ['onec-settings'] as const;

export interface OnecKnownSource {
  id: string;
  profile: string;
  publishedAt: string | null;
}

export interface OnecSettings {
  sourceId: string | null;
  profile: string | null;
  enabled: boolean;
  version: string;
  managed: boolean;
  baseUrl: string | null;
  username: string | null;
  allowLocalHttp: boolean;
  hasPassword: boolean;
  passwordAvailable: boolean;
  legacyAvailable: boolean;
  legacyConflict: boolean;
  legacy?: { legacySourceId: string; baseUrl: string; username: string } | null;
  sources: OnecKnownSource[];
}

export type OnecDraftOperation = 'save' | 'replace' | 'return' | 'migrate';

export interface OnecSettingsRequest {
  operation: OnecDraftOperation | 'enable' | 'disable';
  baseUrl?: string;
  username?: string;
  password?: string;
  allowLocalHttp?: boolean;
  sourceId?: string;
  confirmed?: boolean;
}

export function useOnecSettings() {
  return useQuery({
    queryKey: onecSettingsKey,
    queryFn: ({ signal }) => apiClient.get<OnecSettings>(path, { signal }).then(r => r.data),
    refetchOnWindowFocus: false,
  });
}

export async function checkOnecSettings(version: string, request: OnecSettingsRequest) {
  await apiClient.post(path + '/check', request, { headers: { 'If-Match': version } });
}

export async function saveOnecSettings(version: string, request: OnecSettingsRequest) {
  const { data } = await apiClient.put<OnecSettings>(path, request, { headers: { 'If-Match': version } });
  return data;
}
