import assert from 'node:assert/strict';

const projection = '/api/common-data/system-catalog';
const failure = 'Тестовый отказ повторного чтения каталога.';
const button = (parent, name) => parent.getByRole('button', { name, exact: true });

export async function assertCatalogRefreshFailure(page, state, { cardName, parentName }) {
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

export async function assertCatalogDraftSurvives(page, state, { parentName }) {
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
  const form = page.getByRole('dialog', { name: 'Изменить группу', exact: true });
  const name = form.getByLabel('Название группы');
  const draft = 'Черновик названия';
  await name.fill(draft);

  const refocus = () => page.evaluate(() => document.dispatchEvent(new Event('visibilitychange', { bubbles: true })));
  state.faults.set(projection, failure);
  const staleDate = await page.evaluate(() => Date.now() + 60_000);
  await page.clock.setFixedTime(staleDate);
  await refocus();
  await page.getByText(failure, { exact: true }).waitFor();
  assert.equal(await name.inputValue(), draft);
  assert.equal(await page.getByText(parentName, { exact: true }).count(), 0);

  state.faults.delete(projection);
  await refocus();
  await page.getByText(failure, { exact: true }).waitFor({ state: 'hidden' });
  assert.equal(await name.inputValue(), draft);
  await button(form, 'Отмена').click();
  const confirm = page.getByRole('alertdialog', { name: 'Закрыть без сохранения?' });
  await confirm.waitFor();
  assert.deepEqual(state.writes, []);
}
