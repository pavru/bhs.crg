import { describe, expect, it } from 'vitest';
import { EMPLOYEE_CODE, WORK_TYPE_CODE, WORK_VARIANT_CODE } from '@/shared/api/commonData';
import { catalogEditor } from './catalogInstanceEditors';

describe('catalogEditor', () => {
  it('resolves the server keys for standard, specialized saving and group editors', () => {
    expect(catalogEditor('default')).toBe('ordinary');
    expect(catalogEditor(WORK_TYPE_CODE)).toBe('ordinary');
    expect(catalogEditor(EMPLOYEE_CODE)).toBe('ordinary');
    expect(catalogEditor(WORK_VARIANT_CODE)).toBe('ordinary');
    expect(catalogEditor('classification-group')).toBe('group');
  });

  it('does not open a write form for a missing or unregistered editor', () => {
    expect(catalogEditor(null)).toBeUndefined();
    expect(catalogEditor('probe/custom-form')).toBeUndefined();
    expect(catalogEditor('constructor')).toBeUndefined();
  });
});
