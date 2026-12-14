import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { BASE, launchBrowser, login } from './harness.mjs';

const fixture = JSON.parse(await readFile(process.env.BHS_WORK65_FIXTURE, 'utf8'));
const phase = process.argv[2];
const work = 'Подготовить комплект на складе';
const password = 'Passw0rd!Assign';
const office = '/work-daily-assignments?view=nonproject&date=' + fixture.date;
const browser = await launchBrowser();

try {
  const page = await browser.newPage({ viewport: { width: 1440, height: 900 } });
  page.setDefaultTimeout(15_000);
  const button = name => page.getByRole('button', { name, exact: true });
  const click = name => button(name).click();
  if (phase === 'issue') {
    await login(page, fixture.manager, password);
    await page.goto(BASE + office);
    await click('Выдать задание');
    await page.getByRole('combobox', { name: 'Монтажник', exact: true }).click();
    await page.getByRole('option', { name: 'Иван Соколов', exact: true }).click();
    await page.getByRole('radio', { name: 'Свободное описание', exact: true }).click();
    await page.getByRole('textbox', { name: 'Описание работы' }).fill(work);
    await button('Выдать задание').last().click();
    await page.getByRole('heading', { name: work, exact: true }).waitFor();
    const other = await browser.newPage();
    await login(other, fixture.other, password);
    await other.goto(BASE + office);
    await other.getByText('На эту дату внепроектных заданий нет.', { exact: true }).waitFor();
    assert.equal(await other.getByRole('heading', { name: work, exact: true }).count(), 0);
    console.log('Веб: менеджер выдал задание, второй менеджер его не видит.');
  } else if (phase === 'cancel') {
    await login(page, fixture.manager, password);
    await page.goto(BASE + office);
    await click('Отменить задание');
    await page.getByRole('dialog').getByRole('button', { name: 'Отменить задание', exact: true }).click();
    await page.getByText('Иван Соколов', { exact: true }).waitFor();
    await page.getByText('Отменено', { exact: true }).waitFor();
    console.log('Веб: менеджер отменил задание после офлайн-сохранения.');
  } else if (phase === 'accept') {
    await login(page, fixture.reviewer, password);
    await page.goto(BASE + '/work-review?tab=nonproject');
    await click('Открыть отчёт');
    await page.getByText('Задание отменено', { exact: true }).waitFor();
    assert.equal(await page.getByRole('heading', { name: work, exact: true }).count(), 1);
    await click('Принять отчёт');
    await page.getByText('Нет внепроектных отчётов на приёмке.', { exact: true }).waitFor();
    await page.goto(BASE + '/work-summary?from=' + fixture.date + '&to=' + fixture.date);
    const totals = page.getByRole('region', { name: 'Принятые часы' });
    await totals.getByText('Иван Соколов', { exact: true }).waitFor();
    for (const hours of ['6', '2', '8']) await totals.getByText(hours, { exact: true }).waitFor();
    console.log('Веб: принимающий видит отмену. В сводке 6 ч по стройке, 2 ч вне проекта, итог 8 ч.');
  } else throw new Error('Ожидается этап issue, cancel или accept.');
} finally {
  await browser.close();
}
