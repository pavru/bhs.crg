// @vitest-environment jsdom
import type { ReactNode } from 'react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, cleanup, fireEvent, render, screen, within } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { apiClient } from '@/shared/api/client';
import { useOnecSnapshot, type OnecDetail } from '@/shared/api/onecNomenclature';
import { OnecPositionDetail } from './OnecPositionDetail';
import { OnecTargetPicker } from './OnecTargetPicker';

const context = { sourceId: 'source', generationId: 'generation' };
const matchMedia = window.matchMedia;

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
  window.matchMedia = matchMedia;
});

function renderDesk(children: ReactNode) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  return render(<QueryClientProvider client={client}>{children}</QueryClientProvider>);
}

describe('рабочее место сопоставления с 1С', () => {
  it.each([undefined, 'previous'])('сохраняет выбранную цель через шапку узкого диалога (%s)', async currentId => {
    window.matchMedia = vi.fn().mockImplementation((query: string) => ({
      matches: query.includes('max-width'), addEventListener() {}, removeEventListener() {},
    }));
    vi.spyOn(apiClient, 'get').mockResolvedValue({
      data: { items: [{ id: 'target', name: 'Кабель', article: 'A-1', unit: 'м', type: 'Материал' }], nextOffset: null },
    });
    const onSave = vi.fn(async () => {});
    renderDesk(<OnecTargetPicker currentId={currentId} initialQuery="Кабель" busy={false}
      onClose={() => {}} onSave={onSave} />);

    const dialog = within(screen.getByRole('dialog'));
    const save = dialog.getByRole<HTMLButtonElement>('button', { name: 'Сохранить связь' });
    expect(save.closest('[hidden]')).toBeNull();
    expect(save.disabled).toBe(true);
    fireEvent.click(await dialog.findByRole('radio', { name: /Кабель/ }));
    await act(async () => { fireEvent.click(save); });
    expect(onSave).toHaveBeenCalledExactlyOnceWith('target');
  });

  it('продолжает читать первую страницу снимка после снятия исчезнувшей связи', async () => {
    const missing: OnecDetail = {
      ...context, refKey: 'gone', externalStatus: 'missing', hasMatch: true, target: null,
      version: '1234567890123456789012345678901234567890',
    };
    let publishSnapshot: (() => void) | undefined;
    let snapshotSignal: AbortSignal | undefined;
    const get = vi.spyOn(apiClient, 'get').mockImplementation((path, options) => {
      if (!path.endsWith('/snapshot')) return Promise.resolve({ data: missing });
      snapshotSignal = options?.signal as AbortSignal;
      return new Promise(resolve => {
        publishSnapshot = () => resolve({ data: { ...context, items: [], nextOffset: null } });
      });
    });
    vi.spyOn(apiClient, 'delete').mockResolvedValue({ data: { ...missing, hasMatch: false } });

    function SnapshotProbe() {
      const snapshot = useOnecSnapshot(context, false);
      return <output>{snapshot.status} / {snapshot.fetchStatus}</output>;
    }
    const onRemovedMissing = vi.fn();
    renderDesk(<>
      <SnapshotProbe />
      <OnecPositionDetail context={context} refKey={missing.refKey} catalog={false} canMatch
        report={() => {}} onRemovedMissing={onRemovedMissing} />
    </>);

    expect(await screen.findByText('pending / fetching')).toBeTruthy();
    fireEvent.click(await screen.findByRole('button', { name: 'Снять связь' }));
    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: 'Подтвердить снятие' }));
    });
    expect(onRemovedMissing).toHaveBeenCalledOnce();
    expect(snapshotSignal?.aborted).toBe(false);
    await act(async () => { publishSnapshot?.(); });
    expect(await screen.findByText('success / idle')).toBeTruthy();
    expect(get.mock.calls.filter(([path]) => path.endsWith('/snapshot'))).toHaveLength(1);
  });
});
