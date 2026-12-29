import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiClient } from './client';
import { ACCESS_KEY } from './access';
import { refreshCatalogTypeViews } from './systemCatalog';

/**
 * Роли и их состав прав (issue #951, ТЗ AUTH-5).
 *
 * Список ролей — единственный источник и для редактора, и для назначения роли пользователю:
 * перечень имён на клиенте означал бы, что заведённую администратором роль назначить нечем.
 */

const QK = 'roles';

export interface AppRole {
  /** Техническое имя. Им роль назначают; человеку оно не показывается. */
  name: string;
  title: string;
  summary: string | null;
  /** Системная: состав прав править можно, удалить и переименовать — нет. */
  system: boolean;
  /** Состав прав правил администратор — с этого момента код им не распоряжается. */
  edited: boolean;
  permissions: string[];
  /** Сколько людей носит роль: снятие права затронет ровно их. */
  users: number;
  /**
   * Роль «все права»: состав равен справочнику и правке не подлежит — сервер отвечает 409.
   * Редактор обязан показать это ДО щелчка: галка, которая щёлкается и не сохраняется, —
   * это запрет, о котором узнают, только нарушив его.
   */
  allPermissions: boolean;
}

export interface PermissionInfo {
  code: string;
  /** Что право даёт. */
  gives: string;
  /** К каким данным открывает доступ — отдельный вопрос от «что даёт». */
  opens: string;
  /** С какими правами обычно выдаётся вместе. Подсказка, а не зависимость. */
  usuallyWith: string[];
  /**
   * Входит в составное «читать всё» (`*.read.all`): владелец составного права получает и это.
   * Состав объявляют модули — на клиенте его не вывести ни из кода права, ни из названия.
   */
  readAll: boolean;
  /**
   * Право контракта (plan-21, ТЗ AUTH-8.1): модуль своей группы оно НЕ открывает, а отдаёт его данные
   * другим модулям. Без подписи администратор ждал бы раздела модуля у роли с одной такой галкой.
   */
  contract: boolean;
}

/**
 * Подпись права контракта — одна на редактор ролей и «Мои права» (ТЗ AUTH-5, AUTH-16.7): иначе
 * у одного признака появились бы два описания, и разошлись бы они молча. У обычного права — `null`.
 *
 * @param moduleTitle Название группы права — модуля, который право не открывает.
 */
export function contractPermissionNote(permission: Pick<PermissionInfo, 'contract'>, moduleTitle: string): string | null {
  return permission.contract
    ? `право контракта: не открывает модуль „${moduleTitle}“, данные отдаются другим модулям`
    : null;
}

export interface PermissionGroup {
  /** Код модуля, «core» — ядро, «*» — составные права. */
  module: string;
  title: string;
  permissions: PermissionInfo[];
}

export function useRoles() {
  return useQuery<AppRole[]>({
    queryKey: [QK],
    queryFn: () => apiClient.get('/roles').then(r => r.data),
  });
}

/** Справочник прав с объяснениями. Меняется только вместе с составом модулей. */
export function usePermissionCatalog() {
  return useQuery<PermissionGroup[]>({
    queryKey: [QK, 'permissions'],
    queryFn: () => apiClient.get('/roles/permissions').then(r => r.data),
    staleTime: Infinity,
  });
}

export function useCreateRole() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (dto: { title: string; summary?: string; permissions: string[] }) =>
      apiClient.post<AppRole>('/roles', dto).then(r => r.data),
    onSuccess: () => qc.invalidateQueries({ queryKey: [QK] }),
  });
}

export function useRenameRole() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: ({ name, title, summary }: { name: string; title: string; summary?: string }) =>
      apiClient.put<AppRole>(`/roles/${name}`, { title, summary }).then(r => r.data),
    onSuccess: () => qc.invalidateQueries({ queryKey: [QK] }),
  });
}

export function useSetRolePermissions() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: ({ name, permissions }: { name: string; permissions: string[] }) =>
      apiClient.put<AppRole>(`/roles/${name}/permissions`, { permissions }).then(r => r.data),
    // Правка действует немедленно у всех носителей роли (AUTH-5.1) — в том числе у того, кто её
    // правит: свои права он мог только что и сменить, а по ним строится меню.
    onSuccess: saved => {
      // Сохранённый состав кладём в кэш СРАЗУ, ответом сервера. Раньше здесь был только запрос
      // заново: экран успевал погасить черновик и на один кадр показать прежние галки — снятая
      // возвращалась и снова снималась (ревью #983). Ответ и есть новое состояние роли.
      qc.setQueryData<AppRole[]>([QK], old =>
        old?.map(r => (r.name === saved.name ? saved : r)));
      return Promise.all([
        qc.invalidateQueries({ queryKey: ACCESS_KEY }),
        qc.invalidateQueries({ queryKey: ['users'] }),
        refreshCatalogTypeViews(qc),
      ]);
    },
  });
}

export function useDeleteRole() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (name: string) => apiClient.delete(`/roles/${name}`),
    onSuccess: () => qc.invalidateQueries({ queryKey: [QK] }),
  });
}
