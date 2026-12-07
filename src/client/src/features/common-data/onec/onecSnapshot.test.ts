import { describe, expect, it } from 'vitest';
import type { OnecNode } from '@/shared/api/onecNomenclature';
import { externalStatus, matchesBranch, snapshotIndex, targetIssue } from './onecSnapshot';

function node(refKey: string, parentKey: string | null, fields: Partial<OnecNode> = {}): OnecNode {
  return {
    kind: 'Nomenclature', refKey, parentKey, unitKey: null, code: null, description: refKey, article: null,
    isFolder: false, deletionMark: false, hasMatch: false, match: null, ...fields,
  };
}

describe('снимок номенклатуры 1С', () => {
  it('фильтрует вложенные папки по ключу, даже если названия совпадают', () => {
    const first = node('first', null, { isFolder: true, description: 'Папка' });
    const second = node('second', null, { isFolder: true, description: 'Папка' });
    const nested = node('nested', first.refKey, { isFolder: true });
    const position = node('row', nested.refKey);
    const index = snapshotIndex([position, nested, second, first]);

    expect(index.path(position).ancestors.map(row => row.refKey)).toEqual(['first', 'nested']);
    expect(matchesBranch(position, first.refKey, index)).toBe(true);
    expect(matchesBranch(position, second.refKey, index)).toBe(false);
  });

  it('дополняет частичный путь после получения страницы с родителем', () => {
    const position = node('row', 'folder');
    expect(snapshotIndex([position]).path(position)).toEqual({ ancestors: [], incomplete: true });
    const folder = node('folder', null, { isFolder: true });
    expect(snapshotIndex([position, folder]).path(position)).toEqual({ ancestors: [folder], incomplete: false });
  });

  it('оставляет связанную папку доступной для разбора и показывает скрытую связь', () => {
    const folder = node('folder', null, { isFolder: true, hasMatch: true });
    const emptyFolder = node('empty', null, { isFolder: true });
    expect(snapshotIndex([folder, emptyFolder]).positions).toEqual([folder]);
    expect(externalStatus(folder)).toBe('folder');
    expect(targetIssue(folder.hasMatch, folder.match)).toContain('скрыта');
  });
});
