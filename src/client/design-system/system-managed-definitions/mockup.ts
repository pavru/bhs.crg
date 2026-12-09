import type { LiveMockup } from '../mockup-model';
import { variantNames } from './model';

export const systemManagedDefinitionsMockup: LiveMockup = {
  id: 'core-system-managed-types-03-type-ui',
  title: 'Защита определений типов',
  kind: 'design',
  entry: 'system-managed-definitions.html',
  pages: [
    { path: 'a', title: variantNames.a, width: 1440, height: 900 },
    { path: 'b', title: variantNames.b, width: 1440, height: 900 },
    { path: 'c', title: variantNames.c, width: 1440, height: 900 },
  ],
  aliases: [],
  reference: 'openspec/changes/archive/2026-12-09-core-system-managed-types-00-epic/stage-03-mockups.md',
};
