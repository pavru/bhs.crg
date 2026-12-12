import assert from 'node:assert/strict';
import { launchBrowser } from '../../e2e/harness.mjs';

const root = process.env.CATALOG_URL ?? 'http://127.0.0.1:5263';
const browser = await launchBrowser();
try {
  const page = await browser.newPage({ viewport: { width: 1440, height: 900 } });
  page.setDefaultTimeout(10000);
  const errors = [];
  page.on('pageerror', error => errors.push(error.message));
  page.on('request', request => {
    if (new URL(request.url()).pathname.startsWith('/api/')) errors.push(request.url());
  });
  const button = (label, scope = page) => scope.getByRole('button', { name: label, exact: true });
  const click = (label, scope = page) => button(label, scope).click();
  const text = (label, scope = page) => scope.getByText(label, { exact: true }).waitFor();
  const select = async (label, option, scope = page) => {
    await scope.getByRole('combobox', { name: label, exact: true }).click();
    await page.getByRole('option', { name: option, exact: true }).click();
  };
  const pageSection = title => page.getByRole('region', { name: title, exact: true });
  const manager = pageSection('Управление заданиями');
  const web = pageSection('Монтажник · веб');
  const field = pageSection('BHS.CRG Field');
  const dialog = page.getByRole('dialog');
  const heading = (label, scope) => scope.getByRole('heading', { name: label, exact: true }).waitFor();
  const cable = 'Факт · Прокладка кабеля, м';
  const lamps = 'Факт · Монтаж светильников, шт.';
  const openSync = () => field.getByRole('button', { name: /^Связь/ }).click();
  async function issue(variant) {
    await click('Новое задание', manager);
    await select('Монтажник', 'Иван Соколов · без назначения', manager);
    await select('Раздел', 'По стройке в целом', manager);
    await manager.getByLabel('Дневной объём, м (необязательно)').fill('80');
    if (variant === 'c') {
      await click('Проверить задание', manager);
      await heading('Проверьте задание', manager);
      await click('Назад к форме', manager);
      await click('Проверить задание', manager);
    }
    await click('Выдать задание', manager);
    await text('Задание выдано Ивану Соколову.', manager);
  }
  async function openAssignment(variant, scope, work, linked = false) {
    if (variant === 'c') {
      await click('Открыть смену', scope);
      if (!linked) await click('Выбрать', scope.getByTestId(/^assignment-/).filter({ hasText: work }));
      await click('Ввести факт', scope);
    } else {
      const row = scope.getByTestId(/^assignment-/).filter({ hasText: work });
      await click(linked ? 'Открыть факт' : 'В отчёт', row);
    }
  }
  async function save(variant, scope, mobile) {
    if (variant === 'c') {
      await click('Сверить отчёт', scope);
      await heading('Сверка отчёта', scope);
      await click('К вводу факта', scope);
      await click('Сверить отчёт', scope);
    }
    await click(mobile ? 'Сохранить на устройстве' : variant === 'b' ? 'Сохранить факт' : 'Сохранить отчёт', scope);
  }
  const checkNoOverflow = async () => assert.equal(await page.evaluate(() =>
    document.documentElement.scrollWidth <= document.documentElement.clientWidth), true);

  for (const variant of ['a', 'b', 'c']) {
    await page.setViewportSize({ width: 1440, height: 900 });
    await page.goto(root + '/?section=mockups&project=work-63-extra-site-assignments&page=' + variant);
    await page.frameLocator('iframe[title*="WORK-63"]').getByRole('heading', { name: 'Дополнительные задания на стройке', exact: true }).waitFor();
    await page.goto(root + '/work63.html?page=' + variant);
    await heading('Дополнительные задания', manager);
    await select('Стройка', 'ТП Северная', manager);
    await text('У вас нет доступа к заданиям этой стройки.', manager);
    assert.equal(await button('Новое задание', manager).count(), 0);
    for (const role of ['Руководитель', 'Менеджер с широким охватом']) {
      await select('Полномочия', role);
      await select('Стройка', 'ТП Северная', manager);
      await button('Новое задание', manager).waitFor();
      assert.equal(await button('Приёмка отчётов', manager).count(), 0);
    }
    await select('Полномочия', 'Менеджер своей стройки');
    await issue(variant);
    await click('Монтажник · веб');
    await heading('Мои задания', web);
    await openAssignment(variant, web, 'Прокладка кабеля');
    assert.equal(await web.getByLabel(cable, { exact: true }).inputValue(), '');
    await web.getByLabel(cable, { exact: true }).fill('66');
    await web.getByLabel('Часы за смену', { exact: true }).fill('8');
    await select('Ответ при записи', 'Версия отчёта изменилась');
    await save(variant, web, false);
    await text('Отчёт изменился. Введённые часы и объёмы остались в редакторе.', web);
    assert.equal(await web.getByLabel(cable, { exact: true }).inputValue(), '66');
    await click('Перечитать отчёт', web);
    await select('Ответ при записи', 'Сохранение разрешено');
    if (variant === 'b') await click('Сохранить отчёт', web);
    else await save(variant, web, false);
    await click('К заданиям', web);
    await openAssignment(variant, web, 'Монтаж светильников');
    await web.getByLabel(lamps, { exact: true }).fill('5');
    await save(variant, web, false);
    if (variant === 'b') await click('Весь отчёт', web);
    assert.equal(await web.getByLabel(cable, { exact: true }).inputValue(), '66');
    assert.equal(await web.getByLabel(lamps, { exact: true }).inputValue(), '5');
    assert.equal(await button('Добавить работу из справочника', web).count(), 0);
    await select('Доступ монтажника на ЖК Маяк', 'Есть обычное назначение');
    await button('Добавить работу из справочника', web).waitFor();
    await select('Доступ монтажника на ЖК Маяк', 'Только по заданиям');
    await click('Отчёты', web);
    assert.equal(await button('Открыть отчёт', web).count(), 1);
    await click('Мои задания', web.getByRole('navigation', { name: 'Разделы монтажника' }));
    await openAssignment(variant, web, 'Прокладка кабеля', true);
    assert.equal(await web.getByLabel(cable, { exact: true }).inputValue(), '66');
    if (variant === 'b') await click('Свернуть', web);
    else await click('К заданиям', web);
    await select('Смена', 'Ночная', web);
    await openAssignment(variant, web, 'Прокладка кабеля');
    assert.equal(await web.getByLabel(cable, { exact: true }).inputValue(), '');

    await click('Сбросить пример');
    await click('Сбросить', dialog);
    await click('Выдача · веб');
    await issue(variant);
    await click('Монтажник · Field');
    await page.setViewportSize({ width: 390, height: 844 });
    await checkNoOverflow();
    assert.equal(await field.evaluate(node => getComputedStyle(node).getPropertyValue('--md-sys-color-surface').trim()), '#F9F9FF');
    await text('Показаны задания, сохранённые на устройстве.', field);
    await text('ЖК Маяк', field);
    await click('Отчёты', field);
    await click('Выбрать стройку для обычного ввода', field);
    assert.equal(await button('ЖК Маяк', field).count(), 0);
    await click('Задания', field);
    await select('Ответ при синхронизации', 'В сети · доставка разрешена');
    await openSync();
    await click('Синхронизировать', field);
    await select('Ответ при синхронизации', 'Без сети');
    await click('Задания', field);
    await openAssignment(variant, field, 'Прокладка кабеля');
    assert.equal(await field.getByLabel(cable, { exact: true }).inputValue(), '');
    await field.getByLabel(cable, { exact: true }).fill('65');
    await field.getByLabel('Часы за смену', { exact: true }).fill('8');
    await save(variant, field, true);
    if (variant === 'b') await click('Свернуть', field);
    else await click('К заданиям', field);
    await openAssignment(variant, field, 'Монтаж светильников');
    await field.getByLabel(lamps, { exact: true }).fill('4');
    await save(variant, field, true);
    await page.goto(root + '/work63.html?page=' + variant + '&client=field');
    await openSync();
    await click('Посмотреть сохранённый ввод', field);
    await text('Прокладка кабеля · 65 м', field);
    await text('Монтаж светильников · 4 шт.', field);
    await click('Выдача · веб');
    if (variant === 'a') await click('Прокладка кабеля', manager);
    const cancelArea = variant === 'a' ? manager.getByTestId('manager-detail') : manager.getByTestId('manager-З-242');
    await click('Отменить задание', cancelArea);
    await click('Оставить задание', dialog);
    await click('Отменить задание', cancelArea);
    await click('Отменить задание', dialog);
    await text('Задание отменено.', manager);
    await click('Монтажник · Field');
    await select('Ответ при синхронизации', 'В сети · сервер без разового обмена');
    await click('Синхронизировать', field);
    await text('Сервер пока не поддерживает разовый обмен. Факт дождётся восстановления возможности.', field);
    await text('Прокладка кабеля · 65 м', field);
    await select('Ответ при синхронизации', 'В сети · период закрылся');
    await click('Синхронизировать', field);
    await text('Период закрыт. Введённые часы и объёмы сохранены на устройстве.', field);
    await text('Прокладка кабеля · 65 м', field);
    await click('Задания', field);
    assert.equal(await field.getByText('Прокладка кабеля', { exact: true }).count(), 0);
    await openSync();
    await select('Ответ при синхронизации', 'В сети · изменилась версия');
    await click('Синхронизировать', field);
    await text('Отчёт изменился на сервере. Перечитайте его перед повторной отправкой.', field);
    await click('Перечитать отчёт', field);
    await select('Ответ при синхронизации', 'В сети · доставка разрешена');
    await click('Синхронизировать', field);
    await text('Очередь пуста.', field);
    await click('Синхронизировать', field);
    await click('Отчёты', field);
    assert.equal(await button('Открыть отчёт', field).count(), 1);
    await click('Открыть отчёт', field);
    await click('Подать отчёт', field);
    await click('Выдача · веб');
    await click('Приёмка отчётов', manager);
    await text('Задание З-242 отменено · факт доставлен по подтверждению', manager);
    assert.equal(await manager.getByText('Прокладка кабеля · 65 м', { exact: true }).count(), 1);
    await click('Принять отчёт', manager);
    await text('Иван Соколов · 8 ч · Принят', manager);
    await click('К заданиям', manager);
    await click('Сбросить пример');
    await click('Сбросить', dialog);
    await page.goto(root + '/work63.html?page=' + variant + '&client=field&theme=dark');
    await heading('Мои задания', field);
    assert.equal(await field.evaluate(node => getComputedStyle(node).getPropertyValue('--md-sys-color-surface').trim()), '#111318');
    await openSync();
    await field.getByText('Проверить очередь прежнего Field v1').click();
    await click('Подготовить обычный факт', field);
    await select('Ответ при синхронизации', 'В сети · сервер без разового обмена');
    await click('Синхронизировать', field);
    await text('Очередь пуста.', field);
    await click('Выдача · веб');
    await click('Приёмка отчётов', manager);
    await text('Назначение на стройку снято.', manager);
    await text('Установка коробок · 4 шт.', manager);
    await page.evaluate(() => localStorage.clear());
    console.log(variant + ': каталог, управление, веб-отчёт, Field, отмена, отказы, повтор и очередь v1');
  }
  assert.deepEqual(errors, []);
} finally {
  await browser.close();
}
