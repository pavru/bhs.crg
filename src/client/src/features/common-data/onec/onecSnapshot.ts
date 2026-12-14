import type { ExternalStatus, OnecNode, OnecSummary } from '@/shared/api/onecNomenclature';
import type { OnecBranch } from './OnecBranchFilter';

const collator = new Intl.Collator('ru', { numeric: true });
export const nodeName = (node: OnecNode) => node.description || node.code || node.refKey;

export function snapshotIndex(nodes: OnecNode[]) {
  const folders = new Map<string, OnecNode>();
  const units = new Map<string, OnecNode>();
  const positions: OnecNode[] = [];
  for (const node of nodes) {
    if (node.kind === 'Unit') units.set(node.refKey, node);
    if (node.kind !== 'Nomenclature') continue;
    if (node.isFolder) folders.set(node.refKey, node);
    if (!node.isFolder || node.hasMatch) positions.push(node);
  }

  function path(node: OnecNode) {
    const ancestors: OnecNode[] = [];
    const seen = new Set([node.refKey]);
    let key = node.parentKey;
    while (key && !seen.has(key)) {
      const parent = folders.get(key);
      if (!parent) break;
      ancestors.push(parent);
      seen.add(key);
      key = parent.parentKey;
    }
    return { ancestors: ancestors.reverse(), incomplete: !!key };
  }

  const children = new Map<string | null, OnecNode[]>();
  for (const folder of folders.values()) {
    const parent = folder.parentKey && folders.has(folder.parentKey) ? folder.parentKey : null;
    const siblings = children.get(parent) ?? [];
    siblings.push(folder);
    children.set(parent, siblings);
  }
  for (const siblings of children.values()) siblings.sort((a, b) => collator.compare(nodeName(a), nodeName(b)));

  const branches: OnecBranch[] = [];
  const visited = new Set<string>();
  function visit(roots: OnecNode[]) {
    const stack = [...roots].reverse();
    while (stack.length) {
      const folder = stack.pop()!;
      if (visited.has(folder.refKey)) continue;
      visited.add(folder.refKey);
      const ancestry = path(folder);
      branches.push({
        id: folder.refKey, name: nodeName(folder), depth: ancestry.ancestors.length,
        path: [...ancestry.ancestors, folder].map(nodeName).join(' / '),
      });
      const descendants = children.get(folder.refKey) ?? [];
      for (let i = descendants.length - 1; i >= 0; i--) stack.push(descendants[i]);
    }
  }
  visit(children.get(null) ?? []);
  visit([...folders.values()].filter(folder => !visited.has(folder.refKey)));

  return { positions, branches, path, units };
}

export const externalStatus = (node: OnecNode): ExternalStatus =>
  node.isFolder ? 'folder' : node.deletionMark ? 'markedForDeletion' :
    node.itemType === null ? 'ineligibleType' : 'eligible';
export const externalIssue = (status: ExternalStatus) => ({
  eligible: '', missing: 'Позиция отсутствует в полном снимке',
  folder: 'Позиция стала папкой', markedForDeletion: 'Позиция помечена на удаление в 1С',
  ineligibleType: 'Тип позиции не подтверждён для номенклатуры',
})[status];

export function targetIssue(hasMatch: boolean, target: OnecSummary | null) {
  if (!hasMatch) return '';
  if (!target) return 'Связь сохранена. Карточка скрыта по правам доступа.';
  if (target.status === 'archived') return 'Карточка BHS.CRG в архиве';
  return target.status === 'unavailable' ? 'Карточка BHS.CRG недоступна' : '';
}

export function matchesBranch(node: OnecNode, branch: string, index: ReturnType<typeof snapshotIndex>) {
  return !branch || node.refKey === branch || index.path(node).ancestors.some(parent => parent.refKey === branch);
}
