// @vitest-environment jsdom
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import { MemoryRouter } from 'react-router';
import { apiClient } from '@/shared/api/client';
import type { AccessInfo } from '@/shared/api/access';
import type { Employee } from '@/shared/api/employees';
import type { DocumentType } from '@/shared/api/types';
import type { DeviceDeskResponse, OfficeDevice } from '@/shared/api/workDeviceReplacement';
import { SnackbarProvider } from '@/shared/ui/SnackbarProvider';
import { EmployeeDetail } from './EmployeeDetail';

vi.mock('@/shared/api/client', () => ({ apiClient: { get: vi.fn(), post: vi.fn() } }));

const name = 'Андрей Ким';
const person = (id: string, number: string): Employee => ({
  id, displayName: name, aliases: [], compositeTypeId: 'type', scope: 'System', scopeId: null,
  createdAt: '', updatedAt: '', version: '1', archived: false, data: { number },
  account: { state: 'none', name: null, login: null, dismissedOn: null },
});
const people = [person('first', '041'), person('second', '122')];
const employeeType: DocumentType = {
  id: 'type', name: 'Сотрудник', code: 'Сотрудник', kind: 'Composite', isAbstract: false, allowsProxy: false,
  parentId: null, module: 'core', storage: 'SharedObject', editLevel: 'Open', visibility: 'Shared',
  readChannels: [], schema: { fields: [{ key: 'number', label: 'Табельный номер', type: 'text', tags: ['employee.personnelNumber'] }] },
  pluginBindings: {}, group: null, createdAt: '', updatedAt: '',
};
const firstDevice: OfficeDevice = {
  deviceId: 'device-00000001', version: '11', canReplace: true, reason: null, revokedAt: null, deliveryUntil: null,
  replacedById: null, replacementInvitationId: null, replacementInvitationExpiresAt: null,
  joinedAt: '2026-11-18T08:42:00Z', expiresAt: '2026-12-10T12:00:00Z',
  observation: {
    apkVersionCode: 2143026, pendingReports: 0, oldestPendingDate: null,
    observedAt: '2026-12-01T10:00:00Z', receivedAt: '2026-12-01T10:00:01Z', lastContactAt: '2026-12-01T10:00:01Z',
  },
};
const secondDevice: OfficeDevice = { ...firstDevice, deviceId: 'device-00000002', canReplace: false, observation: null };
const desk = (devices: OfficeDevice[], canInvite = true): DeviceDeskResponse => ({
  devices, canInvite, deliveryDays: 14, today: '2026-12-03', serverNow: '2026-12-03T10:00:00Z',
});

let permissions: string[];
let work: boolean;
let readDesk: (id: string) => Promise<DeviceDeskResponse>;
let readReplacement: () => Promise<OfficeDevice[]>;
const deskCalls = () => vi.mocked(apiClient.get).mock.calls.filter(([url]) => url.endsWith('/desk'));
const refuse = (status: number, error: string) =>
  Object.assign(new Error(error), { isAxiosError: true, response: { status, data: { error } } });

beforeEach(() => {
  permissions = ['core.employees.read', 'work.devices.manage'];
  work = true;
  readDesk = async () => desk([]);
  readReplacement = async () => [firstDevice, secondDevice];
  vi.mocked(apiClient.post).mockReset();
  vi.mocked(apiClient.get).mockReset();
  vi.mocked(apiClient.get).mockImplementation((async (url: string) => {
    if (url === '/account/access') return { data: {
      permissions, modules: [{ code: 'work', title: 'Учёт работ', available: work }],
    } satisfies AccessInfo };
    if (url === '/branding') return { data: { productName: 'BHS.CRG' } };
    if (url.startsWith('/employees/')) return { data: people.find(p => url.endsWith(p.id)) };
    if (url.endsWith('/desk')) return { data: await readDesk(url.split('/')[4]) };
    if (url === '/work/devices/employees/first') return { data: await readReplacement() };
    throw new Error(`Неожиданный запрос ${url}`);
  }) as never);
});
afterEach(cleanup);

function mount() {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const app = (id: string) => <QueryClientProvider client={client}><MemoryRouter><SnackbarProvider>
    <EmployeeDetail key={id} id={id} canEdit={false} types={[employeeType]} familyTypes={[employeeType]} />
  </SnackbarProvider></MemoryRouter></QueryClientProvider>;
  const view = render(app('first'));
  return (id: string) => view.rerender(app(id));
}

async function openDevices() {
  fireEvent.click(await screen.findByRole('tab', { name: 'Полевые устройства' }));
}

it.each([
  { workOn: false, codes: ['core.employees.read', 'work.devices.manage'] },
  { workOn: true, codes: ['core.employees.read', 'core.employees.edit'] },
])('скрывает вкладку и не обращается к Work без доступа', async ({ workOn, codes }) => {
  work = workOn;
  permissions = codes;
  mount();
  await screen.findByTestId('employee-requisites');
  expect(screen.queryByRole('tab', { name: 'Полевые устройства' })).toBeNull();
  expect(deskCalls()).toHaveLength(0);
});

it('читает устройства только после открытия вкладки и адресует приглашение выбранному однофамильцу', async () => {
  const select = mount();
  await screen.findByRole('tab', { name: 'Сведения', selected: true });
  expect(deskCalls()).toHaveLength(0);
  select('second');
  await screen.findByText('122');
  expect(deskCalls()).toHaveLength(0);

  await openDevices();
  fireEvent.click(await screen.findByRole('button', { name: 'Пригласить устройство' }));
  const dialog = within(screen.getByRole('dialog', { name: 'Пригласить устройство' }));
  expect(dialog.getByText('Андрей Ким · таб. № 122')).toBeTruthy();
  vi.mocked(apiClient.post).mockResolvedValueOnce({ data: {
    serverUrl: 'https://localhost', transport: 'https-system', keyFingerprint: null, invitationCode: 'test',
    expiresAt: '2026-12-04T10:00:00Z',
  } });
  fireEvent.click(dialog.getByRole('button', { name: 'Выдать приглашение' }));
  expect(await dialog.findByText(/Одноразовое приглашение действует до/)).toBeTruthy();
  expect(apiClient.post).toHaveBeenCalledWith('/work/devices/employees/second/invitations', expect.any(Object));
  expect(deskCalls().map(([url]) => url)).toEqual(['/work/devices/employees/second/desk']);
});

it('не смешивает поздний ответ предыдущего сотрудника с карточкой однофамильца', async () => {
  let respond!: (data: DeviceDeskResponse) => void;
  const delayed = new Promise<DeviceDeskResponse>(resolve => { respond = resolve; });
  readDesk = id => id === 'first' ? delayed : Promise.resolve(desk([secondDevice], false));
  const select = mount();
  await openDevices();
  await waitFor(() => expect(deskCalls()).toHaveLength(1));
  select('second');
  await screen.findByText('122');
  expect(screen.getByRole('tab', { name: 'Сведения', selected: true })).toBeTruthy();
  await openDevices();
  await screen.findByText('Устройство · 00000002');
  await act(async () => respond(desk([firstDevice])));
  expect(screen.queryByText('Устройство · 00000001')).toBeNull();
  expect(screen.queryByRole('button', { name: 'Пригласить устройство' })).toBeNull();
});

it('при отказе повторного чтения убирает ранее видимые допуски и закрывает диалог', async () => {
  readDesk = async () => desk([firstDevice, secondDevice]);
  mount();
  await openDevices();
  await screen.findByText('Сведения об очереди устарели. Показано последнее измерение телефона.');
  expect(screen.getByText('0 · подтверждено устройством')).toBeTruthy();
  expect(screen.getByText('Неизвестно')).toBeTruthy();
  fireEvent.click(screen.getByRole('button', { name: 'Пригласить устройство' }));
  readDesk = async () => { throw refuse(403, 'Сотрудник вне области менеджера.'); };
  vi.mocked(apiClient.post).mockRejectedValueOnce(refuse(403, 'Сотрудник вне области менеджера.'));
  fireEvent.click(screen.getByRole('button', { name: 'Выдать приглашение' }));
  await waitFor(() => expect(deskCalls()).toHaveLength(2));
  expect(await screen.findByText(/Управление устройствами недоступно/)).toBeTruthy();
  expect(screen.queryByRole('dialog')).toBeNull();
  expect(screen.queryByText('Устройство · 00000001')).toBeNull();
  expect(screen.queryByText(/нет зарегистрированных устройств/)).toBeNull();
});

it('закрывает карточку с прежними данными при отказе чтения допусков для замены', async () => {
  readDesk = async () => desk([firstDevice]);
  mount();
  await openDevices();
  const replace = await screen.findByRole('button', { name: 'Заменить допуск' });
  readDesk = async () => { throw refuse(403, 'Сотрудник вне области менеджера.'); };
  readReplacement = async () => { throw refuse(403, 'Сотрудник вне области менеджера.'); };
  fireEvent.click(replace);
  expect(await screen.findByText(/Управление устройствами недоступно/)).toBeTruthy();
  expect(screen.queryByRole('dialog')).toBeNull();
  expect(screen.queryByText('Устройство · 00000001')).toBeNull();
});

it('после исчезновения устройства предлагает перечитать результаты отзыва', async () => {
  readDesk = async () => desk([firstDevice]);
  mount();
  await openDevices();
  fireEvent.click(await screen.findByRole('button', { name: 'Отозвать устройство' }));
  const dialog = within(await screen.findByRole('dialog', { name: 'Отозвать устройство' }));
  fireEvent.click(dialog.getByRole('radio', { name: /Утеря телефона/ }));
  vi.mocked(apiClient.post).mockRejectedValueOnce(refuse(404, 'Устройство не найдено.'));
  fireEvent.click(dialog.getByRole('button', { name: 'Подтвердить отзыв' }));
  readDesk = async () => desk([]);
  fireEvent.click(await dialog.findByRole('button', { name: 'Перечитать устройство' }));
  expect(await screen.findByText(/нет зарегистрированных устройств/)).toBeTruthy();
  expect(screen.queryByRole('dialog')).toBeNull();
  expect(screen.queryByRole('button', { name: 'Отозвать устройство' })).toBeNull();
});

it('открывает замену переданного из карточки допуска и перечитывает версию после конфликта', async () => {
  readDesk = async () => desk([firstDevice, secondDevice]);
  mount();
  await openDevices();
  fireEvent.click(await screen.findByRole('button', { name: 'Заменить допуск' }));
  const dialog = within(screen.getByRole('dialog', { name: 'Замена допуска устройства' }));
  const selected = await dialog.findByRole('radio', { name: /00000001/ });
  expect(selected.getAttribute('aria-checked')).toBe('true');
  fireEvent.click(dialog.getByRole('button', { name: 'Продолжить замену' }));
  vi.mocked(apiClient.post).mockRejectedValueOnce(refuse(409, 'Устройство тем временем изменили.'));
  fireEvent.click(dialog.getByRole('button', { name: 'Выдать приглашение' }));
  const check = await dialog.findByRole('button', { name: 'Проверить состояние' });
  expect(dialog.queryByRole('textbox', { name: 'Ссылка приглашения' })).toBeNull();
  expect(apiClient.post).toHaveBeenCalledWith('/work/devices/device-00000001/replacement-invitations',
    expect.objectContaining({ changeId: expect.any(String) }), { headers: { 'If-Match': '11' } });
  fireEvent.click(check);
  await dialog.findByRole('button', { name: 'Продолжить замену' });
  expect(vi.mocked(apiClient.get).mock.calls.filter(([url]) => url === '/work/devices/employees/first')).toHaveLength(2);
});
