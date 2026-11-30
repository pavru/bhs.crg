import { apiClient } from './client';

export type DeviceTransport = 'https-system' | 'https-pinned' | 'http';

export type ReplacementDevice = {
  deviceId: string;
  joinedAt: string;
  expiresAt: string;
  revokedAt: string | null;
  reason: 'replacement' | 'dismissal' | 'lost' | null;
  version: string;
  canReplace: boolean;
  replacedById: string | null;
  replacementInvitationId: string | null;
  replacementInvitationExpiresAt: string | null;
};

export type ReplacementRequest = {
  changeId: string;
  serverUrl: string;
  transport: DeviceTransport;
  keyFingerprint: string | null;
};

export type ReplacementInvitation = Omit<ReplacementRequest, 'changeId'> & {
  invitationId: string;
  invitationCode: string;
  expiresAt: string;
};

export async function listReplacementDevices(employeeId: string) {
  return (await apiClient.get<ReplacementDevice[]>(`/work/devices/employees/${employeeId}`)).data;
}

export async function issueReplacementInvitation(deviceId: string, version: string, body: ReplacementRequest) {
  return (await apiClient.post<ReplacementInvitation>(
    `/work/devices/${deviceId}/replacement-invitations`, body, { headers: { 'If-Match': version } },
  )).data;
}

export function replacementInvitationLink(invitation: ReplacementInvitation): string {
  const fields = new URLSearchParams({ invitationCode: invitation.invitationCode, expiresAt: invitation.expiresAt });
  if (invitation.transport === 'https-system') return `${invitation.serverUrl}/m/join#${fields}`;
  fields.set('serverUrl', invitation.serverUrl);
  fields.set('transport', invitation.transport);
  if (invitation.keyFingerprint) fields.set('keyFingerprint', invitation.keyFingerprint);
  return `bhs-crg-field://join?${fields}`;
}
