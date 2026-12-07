import { useState } from 'react';
import { Button } from '@/shared/ui/Button';
import { ListItem } from '@/shared/ui/ListItem';
import { SideSheet } from '@/shared/ui/SideSheet';

export interface OnecBranch {
  id: string;
  name: string;
  path: string;
  depth: number;
}

export function OnecBranchFilter({ branches, branch, onPick }: {
  branches: OnecBranch[];
  branch: string;
  onPick: (branch: string) => void;
}) {
  const [open, setOpen] = useState(false);
  const selected = branches.find(group => group.id === branch);

  function pick(id: string) {
    onPick(id);
    setOpen(false);
  }

  return <>
    <Button variant="outlined" multiline aria-expanded={open} aria-haspopup="dialog"
      onClick={event => { event.currentTarget.focus(); setOpen(true); }}>
      Ветка 1С · {selected?.path ?? (branch ? 'Выбранная ветка' : 'Все ветки')}
    </Button>
    <SideSheet variant="modal" open={open} onClose={() => setOpen(false)} title="Ветки 1С">
      <nav aria-label="Дерево папок 1С">
        <ListItem headline="Все ветки" selected={!branch} onClick={() => pick('')} />
        {branches.map(group => <ListItem key={group.id} headline={group.name} hint={group.path}
          depth={Math.min(group.depth, 6)} selected={group.id === branch} onClick={() => pick(group.id)} />)}
      </nav>
    </SideSheet>
  </>;
}
