// @vitest-environment jsdom
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { apiClient } from '@/shared/api/client';
import type { OnecSettings } from '@/shared/api/onecSettings';
import { OnecSettingsSection } from './OnecSettingsSection';

const access = vi.hoisted(() => ({ permissions: ['core.system.manage'], modules: [] }));
vi.mock('@/shared/api/access', async importOriginal => ({
  ...await importOriginal<typeof import('@/shared/api/access')>(),
  useAccess: () => ({ data: access }),
}));

const current: OnecSettings = {
  sourceId: 'current', profile: 'unf', enabled: true, managed: true, version: 'v1',
  baseUrl: 'https://onec.example.invalid/odata/standard.odata/', username: 'operator',
  allowLocalHttp: false, hasPassword: true, passwordAvailable: true,
  legacyAvailable: false, legacyConflict: false,
  sources: [
    { id: 'current', profile: 'unf', publishedAt: null },
    { id: 'previous', profile: 'unf', publishedAt: null },
  ],
};

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
  localStorage.clear();
  access.permissions = ['core.system.manage'];
});

function renderSettings() {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(<QueryClientProvider client={client}><OnecSettingsSection /></QueryClientProvider>);
}

const checkButton = () => screen.getByRole<HTMLButtonElement>('button', { name: 'Проверить' });
const saveButton = () => screen.getByRole<HTMLButtonElement>('button', { name: 'Сохранить' });
const passwordField = () => screen.getByLabelText<HTMLInputElement>('Пароль');

describe('параметры подключения к 1С', () => {
  it('скрывает раздел и не запрашивает настройку у оператора', () => {
    access.permissions = ['core.onec-nomenclature.read', 'core.onec-nomenclature.refresh'];
    const get = vi.spyOn(apiClient, 'get');
    renderSettings();
    expect(screen.queryByText('Подключение к 1С')).toBeNull();
    expect(get).not.toHaveBeenCalled();
  });

  it('проверяет сохранённые реквизиты, сбрасывает результат при правке и подтверждает новый адрес', async () => {
    vi.spyOn(apiClient, 'get').mockResolvedValue({ data: current });
    const check = vi.spyOn(apiClient, 'post').mockResolvedValue({ data: { compatible: true } });
    const updatedUrl = 'https://new.example.invalid/odata/standard.odata/';
    const save = vi.spyOn(apiClient, 'put').mockResolvedValue({ data: { ...current, baseUrl: updatedUrl, version: 'v2' } });
    renderSettings();
    const address = await screen.findByLabelText('Адрес стандартного OData');
    expect(passwordField().value).toBe('');
    fireEvent.click(checkButton());
    expect(await screen.findByText(/Обязательные справочники доступны/)).toBeTruthy();
    expect(check).toHaveBeenCalledWith('/onec/nomenclature/settings/check',
      expect.objectContaining({ password: '', operation: 'save' }), { headers: { 'If-Match': 'v1' } });

    fireEvent.change(address, { target: { value: updatedUrl } });
    expect(screen.queryByText(/Обязательные справочники доступны/)).toBeNull();
    expect(checkButton().disabled).toBe(true);
    fireEvent.change(passwordField(), { target: { value: 'fresh' } });
    expect(saveButton().disabled).toBe(true);
    fireEvent.click(screen.getByRole('checkbox', { name: 'Адрес относится к той же инфобазе' }));
    fireEvent.click(saveButton());
    expect(await screen.findByText('Подключение проверено и сохранено.')).toBeTruthy();
    expect(save).toHaveBeenCalledWith('/onec/nomenclature/settings',
      expect.objectContaining({ password: 'fresh', baseUrl: updatedUrl, confirmed: true }),
      { headers: { 'If-Match': 'v1' } });
    expect(passwordField().value).toBe('');
  });

  it('после 409 очищает пароль и перечитывает версию только по действию пользователя', async () => {
    const get = vi.spyOn(apiClient, 'get')
      .mockResolvedValueOnce({ data: { ...current, passwordAvailable: false } })
      .mockResolvedValue({ data: { ...current, version: 'v2', username: 'fresh-login' } });
    vi.spyOn(apiClient, 'put').mockRejectedValue(Object.assign(new Error('conflict'), {
      isAxiosError: true, response: { status: 409, data: { code: 'settings-changed' } },
    }));
    renderSettings();
    expect(await screen.findByText(/Не удалось расшифровать пароль/)).toBeTruthy();
    expect(saveButton().disabled).toBe(true);
    fireEvent.change(passwordField(), { target: { value: 'synthetic-new' } });
    fireEvent.click(saveButton());
    expect(await screen.findByText(/Настройку уже изменили/)).toBeTruthy();
    expect(passwordField().value).toBe('');
    expect(saveButton().disabled).toBe(true);
    expect(get).toHaveBeenCalledOnce();
    fireEvent.click(screen.getByRole('button', { name: 'Перечитать' }));
    await waitFor(() => expect(screen.getByLabelText<HTMLInputElement>('Логин 1С').value).toBe('fresh-login'));
  });

  it('показывает подтверждения и скрывает переключатель обмена при замене и возврате', async () => {
    vi.spyOn(apiClient, 'get').mockResolvedValue({ data: { ...current, enabled: false } });
    renderSettings();
    const exchange = { name: 'Включить обмен' };
    expect(await screen.findByRole('button', exchange)).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: 'Заменить базу' }));
    expect(screen.getByRole('checkbox', { name: 'Подключаю другую инфобазу' })).toBeTruthy();
    expect(screen.queryByRole('button', exchange)).toBeNull();
    expect(passwordField().value).toBe('');
    fireEvent.click(screen.getByRole('button', { name: 'Отмена' }));
    expect(screen.getByRole('button', exchange)).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: 'Вернуться к прежней базе' }));
    expect(screen.queryByRole('button', exchange)).toBeNull();
    expect(screen.getByRole('checkbox', { name: 'Реквизиты относятся к выбранной прежней базе' })).toBeTruthy();
    expect(screen.getByRole('combobox', { name: 'Прежняя база' })).toBeTruthy();
  });

  it('требует подтвердить перенос настроек сервера', async () => {
    vi.spyOn(apiClient, 'get').mockResolvedValue({ data: {
      ...current, baseUrl: null, username: null, legacyAvailable: true, managed: false,
    } });
    renderSettings();
    expect(await screen.findByRole('button', { name: 'Выключить обмен' })).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: 'Перенести настройки' }));
    expect(screen.queryByRole('button', { name: 'Выключить обмен' })).toBeNull();
    const button = screen.getByRole<HTMLButtonElement>('button', { name: 'Перенести' });
    expect(button.disabled).toBe(true);
    expect(screen.queryByLabelText('Пароль')).toBeNull();
    fireEvent.click(screen.getByRole('checkbox', { name: 'Подтверждаю перенос настроек сервера' }));
    expect(button.disabled).toBe(false);
  });
});
