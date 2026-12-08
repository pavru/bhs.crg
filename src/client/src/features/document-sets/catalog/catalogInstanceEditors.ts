import { EMPLOYEE_CODE, WORK_TYPE_CODE, WORK_VARIANT_CODE } from '@/shared/api/commonData';

const catalogEditors = {
  default: 'ordinary',
  [EMPLOYEE_CODE]: 'ordinary',
  [WORK_TYPE_CODE]: 'ordinary',
  [WORK_VARIANT_CODE]: 'ordinary',
  'classification-group': 'group',
} as const;

/** Ключ обязательного редактора приходит с сервера. Неизвестный ключ оставляет просмотр. */
export function catalogEditor(key: string | null | undefined) {
  return key && Object.hasOwn(catalogEditors, key) ? catalogEditors[key as keyof typeof catalogEditors] : undefined;
}
