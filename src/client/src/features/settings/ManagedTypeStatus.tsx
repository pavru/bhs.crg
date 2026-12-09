import { LockIcon } from '@/shared/ui/icons';
import { StatusText } from '@/shared/ui/StatusText';

export function ManagedTypeStatus() {
  return <StatusText icon={LockIcon} tone="quiet">Управляется системой</StatusText>;
}
