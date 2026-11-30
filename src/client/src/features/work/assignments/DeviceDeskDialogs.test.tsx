// @vitest-environment jsdom
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { expect, it, vi } from 'vitest';
import { apiClient } from '@/shared/api/client';
import type { DeviceDeskResponse, OfficeDevice } from '@/shared/api/workDeviceReplacement';
import { DeviceRevokeDialog } from './DeviceDeskDialogs';

vi.mock('@/shared/api/client', () => ({ apiClient: { post: vi.fn() } }));

it('показывает утерю текстом и прекращает досылку только по подтверждению с If-Match', async () => {
  const device: OfficeDevice = {
    deviceId: 'phone', joinedAt: '2026-11-18T08:42:00Z', expiresAt: '2026-12-10T12:00:00Z',
    revokedAt: '2026-11-26T12:00:00Z', deliveryUntil: '2026-12-10T12:00:00Z', reason: 'replacement',
    version: '71', canReplace: true, replacedById: null,
    replacementInvitationId: null, replacementInvitationExpiresAt: null, observation: null,
  };
  const desk: DeviceDeskResponse = {
    devices: [device], canInvite: true, deliveryDays: 14, today: '2026-12-01', serverNow: '2026-12-01T10:00:00Z',
  };
  const onChanged = vi.fn();
  vi.mocked(apiClient.post).mockResolvedValueOnce({ data: {} });
  render(<QueryClientProvider client={new QueryClient()}>
    <DeviceRevokeDialog device={device} liveDevice={device} desk={desk} onClose={vi.fn()} onChanged={onChanged}>
      <p>Устройство</p>
    </DeviceRevokeDialog>
  </QueryClientProvider>);

  expect(screen.getByText('Причина отзыва — Утеря телефона')).toBeTruthy();
  expect(screen.getByText('Доступ закрывается сразу. Досылка прекращается.')).toBeTruthy();
  expect(screen.queryByRole('radio')).toBeNull();
  expect(apiClient.post).not.toHaveBeenCalled();

  fireEvent.click(screen.getByRole('button', { name: 'Подтвердить отзыв' }));
  await waitFor(() => expect(onChanged).toHaveBeenCalledOnce());
  expect(apiClient.post).toHaveBeenCalledExactlyOnceWith(
    '/work/devices/phone/revoke', { reason: 'lost' }, { headers: { 'If-Match': '71' } },
  );
});
