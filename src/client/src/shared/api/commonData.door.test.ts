import { describe, expect, it } from 'vitest';
import { EMPLOYEE_CODE, WORK_TYPE_CODE, WORK_VARIANT_CODE, archiveRequest, ownDoorCode, ownDoorRoot, recordWriteBase, recordWritePermission } from './commonData';

describe('адрес записи по типу — дверь видов работ (WORK-59)', () => {
  it.each([
    [WORK_TYPE_CODE, '/work-types', 'core.worktypes.edit'],
    [WORK_VARIANT_CODE, '/work-variants', 'core.worktypes.edit'],
    [EMPLOYEE_CODE, '/employees', 'core.employees.edit'],
  ])('использует серверное семейство %s для общей формы', (code, base, permission) => {
    const types = [
      { id: 'root', code: code.toLowerCase(), parentId: null, ownDoorCode: code, ownDoorRootId: 'root', ownDoorPreferredRootId: 'exact' },
      { id: 'child', code: `${code}Подтип`, parentId: 'root', ownDoorCode: code, ownDoorRootId: 'root', ownDoorPreferredRootId: 'exact' },
      { id: 'exact', code, parentId: null, ownDoorCode: code, ownDoorRootId: 'exact', ownDoorPreferredRootId: 'exact' },
      { id: 'ordinary', code: 'ОбычныйТип', parentId: 'root', ownDoorCode: null },
      { id: 'empty', code: 'ОбычныйТип2', parentId: 'root', ownDoorCode: '' },
    ];
    const door = ownDoorCode('child', types.slice(1));
    expect(recordWriteBase(door)).toBe(base);
    expect(recordWritePermission(door)).toBe(permission);
    expect(ownDoorRoot(types, code)?.id).toBe('exact');
    expect(ownDoorRoot([{ ...types[0], ownDoorPreferredRootId: null }], code)).toBeUndefined();
    expect(recordWriteBase(ownDoorCode('ordinary', types))).toBe('/common-data');
    expect(recordWriteBase(ownDoorCode('empty', types))).toBe('/common-data');
  });

  it('вид работы пишется своей дверью, остальное — общим адресом', () => {
    expect(recordWriteBase(WORK_TYPE_CODE)).toBe('/work-types');
    expect(recordWriteBase('Организация')).toBe('/common-data');
    // Тип не найден — запись ядра общего адреса: дверь видов работ по догадке не выбирается.
    expect(recordWriteBase(undefined)).toBe('/common-data');
  });

  it('подтип вида работы — тоже вид работы: дверь ищется по цепочке предков', () => {
    const types = [
      { id: 'w', code: WORK_TYPE_CODE, parentId: null },
      { id: 'w2', code: 'ВидРаботыЭлектромонтаж', parentId: 'w' },
      { id: 'w3', code: 'ВидРаботыКабель', parentId: 'w2' },
      { id: 'o', code: 'Организация', parentId: null },
      // Петля в данных не вешает поиск.
      { id: 'a', code: 'А', parentId: 'b' }, { id: 'b', code: 'Б', parentId: 'a' },
    ];
    expect(ownDoorCode('w3', types)).toBe(WORK_TYPE_CODE);
    expect(recordWriteBase(ownDoorCode('w2', types))).toBe('/work-types');
    expect(ownDoorCode('o', types)).toBeUndefined();
    expect(ownDoorCode('a', types)).toBeUndefined();
    expect(ownDoorCode('нет-такого', types)).toBeUndefined();
  });

  it('право записи — своё у классификатора', () => {
    expect(recordWritePermission(WORK_TYPE_CODE)).toBe('core.worktypes.edit');
    expect(recordWritePermission(undefined)).toBe('core.catalog.edit');
  });

  it('в архив вид работы уходит дверью и с версией', () => {
    expect(archiveRequest({ id: 'w1', archived: true, doorCode: WORK_TYPE_CODE, version: '7' }))
      .toEqual({ url: '/work-types/w1/archive', headers: { 'If-Match': '7' } });
  });

  it('вернуть из архива без версии можно общим адресом — он возвращает любую запись', () => {
    expect(archiveRequest({ id: 'w1', archived: false, doorCode: WORK_TYPE_CODE }))
      .toEqual({ url: '/common-data/w1/unarchive' });
    expect(archiveRequest({ id: 'w1', archived: false, doorCode: WORK_TYPE_CODE, version: '8' }))
      .toEqual({ url: '/work-types/w1/unarchive', headers: { 'If-Match': '8' } });
  });

  it('прочие записи архивируются общим адресом без версии', () => {
    expect(archiveRequest({ id: 'o1', archived: true, doorCode: 'Организация', version: '3' }))
      .toEqual({ url: '/common-data/o1/archive' });
  });
});

describe('дверь сотрудников — единственная (решение владельца по C15, work-01)', () => {
  it('сотрудник и его подтип пишутся адресом /employees под правом сотрудников', () => {
    const types = [
      { id: 'p', code: 'Персона', parentId: null },
      { id: 'e', code: EMPLOYEE_CODE, parentId: 'p' },
      { id: 'e2', code: 'СотрудникМонтажник', parentId: 'e' },
    ];
    expect(recordWriteBase(ownDoorCode('e2', types))).toBe('/employees');
    expect(recordWritePermission(ownDoorCode('e', types))).toBe('core.employees.edit');
    // Предок сотрудника — общий справочник: закрыта семья «Сотрудника», а не его родитель.
    expect(ownDoorCode('p', types)).toBeUndefined();
  });

  it('в архив сотрудник уходит дверью и с версией', () => {
    expect(archiveRequest({ id: 's1', archived: true, doorCode: EMPLOYEE_CODE, version: '5' }))
      .toEqual({ url: '/employees/s1/archive', headers: { 'If-Match': '5' } });
  });
});

describe('дверь вариантов вида работ (WORK-49, work-06)', () => {
  it('вариант и его подтип пишутся адресом /work-variants под правом классификатора', () => {
    const types = [
      { id: 'w', code: WORK_TYPE_CODE, parentId: null },
      { id: 'v', code: WORK_VARIANT_CODE, parentId: null },
      { id: 'v2', code: 'ВариантРаботыКабель', parentId: 'v' },
    ];
    expect(recordWriteBase(ownDoorCode('v2', types))).toBe('/work-variants');
    expect(recordWritePermission(ownDoorCode('v', types))).toBe('core.worktypes.edit');
    // Вариант — не вид работы: у каждого справочника своя дверь, хоть право и одно.
    expect(recordWriteBase(ownDoorCode('w', types))).toBe('/work-types');
  });

  it('в архив и из архива вариант уходит дверью и с версией', () => {
    expect(archiveRequest({ id: 'v1', archived: true, doorCode: WORK_VARIANT_CODE, version: '4' }))
      .toEqual({ url: '/work-variants/v1/archive', headers: { 'If-Match': '4' } });
    expect(archiveRequest({ id: 'v1', archived: false, doorCode: WORK_VARIANT_CODE, version: '5' }))
      .toEqual({ url: '/work-variants/v1/unarchive', headers: { 'If-Match': '5' } });
  });
});
