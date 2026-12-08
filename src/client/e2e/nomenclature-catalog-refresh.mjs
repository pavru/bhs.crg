import assert from 'node:assert/strict';

export async function assertCatalogRefreshFailure(page, state, { cardName, parentName }) {
  const projection = '/api/common-data/system-catalog';
  const failure = 'Тестовый отказ повторного чтения каталога.';
  const button = (parent, name) => parent.getByRole('button', { name, exact: true });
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
