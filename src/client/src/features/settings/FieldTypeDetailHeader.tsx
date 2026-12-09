import { useCan } from '@/shared/api/access';
import { CORE_OWNER, ownerTitle } from '@/shared/api/typeOwners';
import { ContentCopy, Delete } from '@/shared/ui/icons';
import { DetailHeader, DetailTitle } from '@/shared/ui/ListDetailShell';
import { RowActionsMenu } from '@/shared/ui/RowActionsMenu';
import { GroupPicker } from './TypeGroupAccordion';
import { ManagedTypeStatus } from './ManagedTypeStatus';

export function FieldTypeDetailHeader({ name, code, chip, usedBy, dirty, saving, onSaveAll, onRevert, onDuplicate, allGroups, group, onGroup, onDelete, managed, module = CORE_OWNER }: {
  name: string; code: string; chip: string; usedBy: number;
  dirty: boolean; saving: boolean; onSaveAll?: () => Promise<void>; onRevert?: () => void; onDuplicate?: () => void;
  allGroups: string[]; group: string | null; onGroup?: (g: string | null) => void;
  onDelete?: () => void;
  managed?: boolean;
  module?: string;
}) {
  const { access } = useCan();
  const badge = 'text-body-small px-2 py-0.5 rounded-full font-medium';
  return (
    <DetailHeader dirty={dirty} saving={saving} onSaveAll={onSaveAll} onRevert={onRevert}
      heading={
        <>
          <div className="flex items-center gap-2 flex-wrap">
            <DetailTitle>{name || '(без названия)'}</DetailTitle>
            {managed && <ManagedTypeStatus />}
            <span className={`${badge} bg-surface-container text-on-surface-variant`}>{chip}</span>
            {usedBy > 0 && <span className={`${badge} bg-primary-container text-on-primary-container`}>используется: {usedBy}</span>}
          </div>
          <div className="flex flex-wrap gap-x-3 text-body-small text-on-surface-variant">
            <span className="font-mono">{code}</span>
            <span>Владелец · {ownerTitle(module, access)}</span>
          </div>
        </>
      }
      actions={
        <>
          {onGroup && <GroupPicker groups={allGroups} value={group} onChange={onGroup} />}
          {(onDuplicate || onDelete) && <RowActionsMenu ariaLabel="Действия типа" actions={[
            ...(onDuplicate ? [{ key: 'dup', label: 'Дублировать', icon: ContentCopy, onSelect: onDuplicate }] : []),
            ...(onDelete ? [{ key: 'del', label: 'Удалить', danger: true, icon: Delete, onSelect: onDelete }] : []),
          ]} />}
        </>
      } />
  );
}
