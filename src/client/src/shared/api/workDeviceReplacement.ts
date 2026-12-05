import { isAxiosError } from 'axios';
import { apiClient } from './client';

export type DeviceEmployee = { employeeId: string; employeeName: string; personnelNumber?: string | null };

export function deviceEmployeeLabel(employee: DeviceEmployee) {
  return employee.personnelNumber
    ? `${employee.employeeName} · таб. № ${employee.personnelNumber}`
    : employee.employeeName;
}

export function deviceAccessRefused(error: unknown) {
  return isAxiosError(error) && [401, 403, 501].includes(error.response?.status ?? 0);
}

export type DeviceTransport = 'https-system' | 'https-pinned' | 'http';
export type DeviceRevocationReason = 'replacement' | 'dismissal' | 'lost';
export const deviceReasonLabel = { replacement: 'Замена телефона', dismissal: 'Увольнение', lost: 'Утеря телефона' };

export type ReplacementDevice = {
  deviceId: string;
  joinedAt: string;
  expiresAt: string;
  revokedAt: string | null;
  reason: DeviceRevocationReason | null;
  version: string;
  canReplace: boolean;
  replacedById: string | null;
  replacementInvitationId: string | null;
  replacementInvitationExpiresAt: string | null;
};

export type DeviceInvitationRequest = {
  serverUrl: string;
  transport: DeviceTransport;
  keyFingerprint: string | null;
};

export type DeviceInvitation = DeviceInvitationRequest & {
  invitationCode: string;
  expiresAt: string;
};
export type ReplacementRequest = DeviceInvitationRequest & { changeId: string };
export type ReplacementInvitation = DeviceInvitation & { invitationId: string };

export type DeviceObservation = {
  apkVersionCode: number;
  pendingReports: number;
  oldestPendingDate: string | null;
  observedAt: string;
  receivedAt: string;
  lastContactAt: string;
};

export type OfficeDevice = ReplacementDevice & {
  deliveryUntil: string | null;
  observation: DeviceObservation | null;
};

export type DeviceDeskResponse = {
  devices: OfficeDevice[];
  canInvite: boolean;
  deliveryDays: number;
  today: string;
  serverNow: string;
};

export const deviceDeskKey = (employeeId: string) => ['work', 'device-desk', employeeId] as const;

export async function readDeviceDesk(employeeId: string, signal?: AbortSignal) {
  return (await apiClient.get<DeviceDeskResponse>(`/work/devices/employees/${employeeId}/desk`, { signal })).data;
}

export async function issueDeviceInvitation(employeeId: string, body: DeviceInvitationRequest) {
  return (await apiClient.post<DeviceInvitation>(`/work/devices/employees/${employeeId}/invitations`, body)).data;
}

export async function revokeDevice(deviceId: string, version: string, reason: DeviceRevocationReason) {
  await apiClient.post(`/work/devices/${deviceId}/revoke`, { reason }, { headers: { 'If-Match': version } });
}

export async function listReplacementDevices(employeeId: string, signal?: AbortSignal) {
  return (await apiClient.get<ReplacementDevice[]>(`/work/devices/employees/${employeeId}`, { signal })).data;
}

export async function issueReplacementInvitation(deviceId: string, version: string, body: ReplacementRequest) {
  return (await apiClient.post<ReplacementInvitation>(
    `/work/devices/${deviceId}/replacement-invitations`, body, { headers: { 'If-Match': version } },
  )).data;
}

export function deviceInvitationLink(invitation: DeviceInvitation): string {
  const fields = new URLSearchParams({ invitationCode: invitation.invitationCode, expiresAt: invitation.expiresAt });
  if (invitation.transport === 'https-system') return `${invitation.serverUrl}/m/join#${fields}`;
  fields.set('serverUrl', invitation.serverUrl);
  fields.set('transport', invitation.transport);
  if (invitation.keyFingerprint) fields.set('keyFingerprint', invitation.keyFingerprint);
  return `bhs-crg-field://join?${fields}`;
}

export function deviceServerAddress(raw: string, transport: DeviceTransport) {
  try {
    const url = new URL(raw.trim());
    const protocol = transport === 'http' ? 'http:' : 'https:';
    if (url.protocol === protocol && url.pathname === '/' && !url.username && !url.password && !url.search && !url.hash)
      return url.origin;
  } catch { /* Сохраняем исходное поле для исправления. */ }
  return null;
}

export function isDeviceKeyFingerprint(value: string) {
  return /^sha256\/[A-Za-z0-9+/]{43}=$/.test(value);
}
