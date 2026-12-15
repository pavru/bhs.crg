import { describe, expect, it } from 'vitest';
import type { MaterialQualityLink } from '@/shared/api/qualityDocs';
import type { CatalogScope } from '@/shared/api/types';
import { materialLinkFor } from './materialRow';

const row = { key: 'муфта | guid', legacyKey: 'муфта | ', label: 'Муфта', idValues: ['Муфта'] };

function link(materialKey: string, scope: CatalogScope): MaterialQualityLink {
  return {
    id: `${scope}/${materialKey}`, scope, materialKey, qualityDocumentId: 'certificate',
    qualityDocumentName: 'Сертификат', createdAt: '', updatedAt: '',
  };
}

describe('Подбор связи для точного и прежнего ключа материала', () => {
  it('в той же области выбирает точную связь', () => {
    const exact = link(row.key, 'Set');
    const legacy = link(row.legacyKey, 'Set');
    const links = new Map([[row.key, exact], [row.legacyKey, legacy]]);
    expect(materialLinkFor(row, key => links.get(key))).toEqual(exact);
    links.delete(row.key);
    expect(materialLinkFor(row, key => links.get(key))).toEqual(legacy);
  });

  it('сохраняет приоритет узкой области у прежней связи', () => {
    const exact = link(row.key, 'System');
    const legacy = link(row.legacyKey, 'Set');
    const links = new Map([[row.key, exact], [row.legacyKey, legacy]]);
    expect(materialLinkFor(row, key => links.get(key))).toEqual(legacy);
  });
});
