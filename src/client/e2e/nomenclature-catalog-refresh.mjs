import assert from 'node:assert/strict';

const projection = '/api/common-data/system-catalog';
const failure = 'Тестовый отказ повторного чтения каталога.';
const button = (parent, name) => parent.getByRole('button', { name, exact: true });

async function assertCatalogRefreshFailure(page, state, { cardName, parentName }) {
  const row = button(page, 'Редактировать «' + cardName + '»');
  await row.waitFor();
  await button(page, 'Управление группами').click();
  const management = page.getByRole('dialog', { name: 'Управление группами', exact: true });
  await button(management, 'Изменить ' + parentName).click();
  const form = page.getByRole('dialog', { name: 'Изменить группу', exact: true });
  await form.getByLabel('Название группы').fill('Монтаж');
  state.faults.set(projection, failure);
  await button(form, 'Сохранить группу').click();
  await page.getByRole('alert').getByText(failure, { exact: true }).waitFor();
  await row.waitFor({ state: 'hidden' });
  assert.equal(await button(page, 'Добавить запись').count(), 0);

  state.faults.delete(projection);
  await button(page, 'Повторить чтение').click();
  await row.waitFor();
  assert.equal(state.writes.length, 1);
}

async function assertCatalogDraftSurvives(page, state, { parentName }) {
  const groupTypeId = 'ef7f892e-efb8-4cf5-9a9e-c54fa420a2f9';
  const group = state.groups.find(item => item.name === parentName);
  state.catalogProjection = {
    entries: [{
      id: group.id, compositeTypeId: groupTypeId, displayName: group.name, version: group.version,
      archived: false, scope: 'System', scopeId: null, data: {}, aliases: [],
    }],
    types: [{ id: groupTypeId, code: 'ГруппаКлассификации', name: 'Группа', kind: 'Composite', managed: true }],
    groups: [{ ...group, tree: 'nomenclature', treeLabel: 'Номенклатура', parentName: null, editEditor: 'classification-group' }],
    trees: [{ code: 'nomenclature', label: 'Номенклатура', createEditor: 'classification-group' }],
  };
  const target = new URL('/common-data', page.url());
  target.search = new URLSearchParams({ type: groupTypeId, entry: group.id }).toString();
  await page.goto(target.toString());
  await button(page, 'Изменить').click();
  await checkDraftAfterRefresh(page, state, 'Изменить группу', parentName);
}

async function assertNomenclatureGroupDraftSurvives(page, state, { cardName, parentName }) {
  await button(page, 'Управление группами').click();
  const sheet = page.getByRole('dialog', { name: 'Управление группами', exact: true });
  await button(sheet, 'Изменить ' + parentName).click();
  await checkDraftAfterRefresh(page, state, 'Изменить группу', cardName);
}

async function assertWorkTypeGroupDraftSurvives(page, state) {
  const groupName = 'Подготовка';
  const workTypeName = 'Подготовка трассы';
  const typeId = 'c0d04192-eee2-47b3-8434-631de735b669';
  state.catalogProjection = {
    entries: [{
      ...state.cards[0], compositeTypeId: typeId, displayName: workTypeName,
    }],
    types: [{ id: typeId, code: 'ВидРаботы', name: 'Вид работы', kind: 'Composite', managed: true }],
    workTypeTypeIds: [typeId],
    workTypeRootId: typeId,
  };
  await page.route('**/api/work-types/groups', route => route.fulfill({
    json: [{ id: 'preparation', name: groupName, version: '4', path: [groupName], parentId: null }],
  }));
  await page.route('**/api/work-types/card/groups', route => route.fulfill({
    json: { workTypeId: 'card', version: '0', groupIds: [] },
  }));
  const target = new URL('/common-data', page.url());
  target.searchParams.set('type', typeId);
  await page.goto(target.toString());
  await button(page, 'Группы видов работ').click();
  const sheet = page.getByRole('dialog', { name: 'Группы видов работ', exact: true });
  await button(sheet, 'Изменить группу ' + groupName).click();
  await checkDraftAfterRefresh(page, state, 'Редактировать группу', workTypeName);
}

async function checkDraftAfterRefresh(page, state, title, catalogName) {
  const form = page.getByRole('dialog', { name: title, exact: true });
  const name = form.getByLabel('Название группы');
  const draft = 'Черновик названия';
  await name.fill(draft);

  const refocus = () => page.evaluate(() => document.dispatchEvent(new Event('visibilitychange', { bubbles: true })));
  state.faults.set(projection, failure);
  const staleDate = await page.evaluate(() => Date.now() + 60_000);
  await page.clock.setFixedTime(staleDate);
  await refocus();
  await page.getByText(failure, { exact: true }).waitFor();
  assert.equal(await name.inputValue({ timeout: 2500 }), draft);
  await page.getByText(catalogName, { exact: true }).waitFor({ state: 'hidden' });

  state.faults.delete(projection);
  await refocus();
  await page.getByText(failure, { exact: true }).waitFor({ state: 'hidden' });
  assert.equal(await name.inputValue(), draft);
  await button(form, 'Отмена').click();
  const confirm = page.getByRole('alertdialog', { name: 'Закрыть без сохранения?' });
  await confirm.waitFor();
  assert.deepEqual(state.writes, []);
  assert.deepEqual(state.unexpected, []);
}

export const catalogRefreshChecks = [
  ['Отказ повторного чтения скрывает устаревшие строки и действия', assertCatalogRefreshFailure],
  ['Отказ фонового чтения сохраняет черновик в карточке группы', assertCatalogDraftSurvives],
  ['Отказ фонового чтения сохраняет черновик в управлении группами номенклатуры', assertNomenclatureGroupDraftSurvives],
  ['Отказ фонового чтения сохраняет черновик в группах видов работ', assertWorkTypeGroupDraftSurvives],
];
