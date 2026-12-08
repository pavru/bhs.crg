// @vitest-environment jsdom

import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import type { ReactNode } from 'react';
import { expect, it, vi } from 'vitest';
import type { SchemaField } from '@/shared/api/schema';
import { CreateForm } from './CreateForm';

const { create } = vi.hoisted(() => ({ create: vi.fn() }));

vi.mock('@/shared/api/documentTypes', () => ({
  useCreateDocumentType: () => ({ mutateAsync: create }),
}));
vi.mock('@/shared/api/access', () => ({
  NO_ACCESS: { modules: [] },
  useAccess: () => ({ data: { modules: [{ code: 'work', title: 'Учёт работ' }] } }),
}));
vi.mock('@/shared/api/primitiveTypes', () => ({ useListPrimitiveTypes: () => ({ data: [] }) }));
vi.mock('@/shared/api/enumTypes', () => ({
  useListEnumTypes: () => ({ data: [{ id: 'statuses', name: 'Статусы', module: 'work' }] }),
}));
vi.mock('@/shared/ui/Modal', () => ({
  ModalButtons: ({ children }: { children: ReactNode }) => <div>{children}</div>,
  ModalPrimary: ({ children }: { children: ReactNode }) => <button type="submit">{children}</button>,
  ModalExit: () => null,
}));
vi.mock('@/shared/ui/Select', () => ({
  Select: ({ label, value, onValueChange, children }: {
    label: string; value: string; onValueChange: (value: string) => void; children: ReactNode;
  }) => <select aria-label={label} value={value} onChange={event => onValueChange(event.target.value)}>{children}</select>,
  SelectItem: ({ value, children }: { value: string; children: ReactNode }) => <option value={value}>{children}</option>,
}));
vi.mock('./FieldBuilder', () => ({
  JsonPreview: () => null,
  FieldBuilder: ({ owner, fields, onChange }: {
    owner: string; fields: SchemaField[]; onChange: (fields: SchemaField[]) => void;
  }) => <>
    {owner === 'work' && <button type="button" onClick={() => onChange([
      { key: 'status', title: 'Статус', type: 'enum', typeId: 'statuses', required: false },
    ])}>Выбрать перечисление модуля</button>}
    {fields.map(field => <span key={field.key}>{field.title}</span>)}
  </>,
}));

it('сохраняет поле в черновике, но блокирует создание после смены его владельца на чужого', async () => {
  create.mockResolvedValue({});
  render(<CreateForm kind="Composite" allDocTypes={[]} onClose={vi.fn()} onCreated={vi.fn()} />);
  fireEvent.change(screen.getByLabelText('Наименование'), { target: { value: 'Справочник' } });
  const owner = screen.getByLabelText('Владелец');
  fireEvent.change(owner, { target: { value: 'work' } });
  fireEvent.click(screen.getByRole('button', { name: 'Выбрать перечисление модуля' }));
  fireEvent.change(owner, { target: { value: 'core' } });
  fireEvent.click(screen.getByRole('button', { name: 'Создать' }));

  expect(screen.getByText('Выберите другой тип', { exact: false })).toBeTruthy();
  expect(screen.getByText('Статус')).toBeTruthy();
  expect(create).not.toHaveBeenCalled();

  fireEvent.change(owner, { target: { value: 'work' } });
  fireEvent.click(screen.getByRole('button', { name: 'Создать' }));
  await waitFor(() => expect(create).toHaveBeenCalledOnce());
  expect(create).toHaveBeenCalledWith(expect.objectContaining({ module: 'work', schema: expect.stringContaining('statuses') }));
});
