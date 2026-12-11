import assert from 'node:assert/strict';
import { launchBrowser } from '../../e2e/harness.mjs';

const root = process.env.CATALOG_URL ?? 'http://127.0.0.1:5266';
const browser = await launchBrowser();
try {
  const page = await browser.newPage({ viewport: { width: 1450, height: 900 } });
  page.setDefaultTimeout(7500);
  const errors = [];
  page.on('pageerror', err => errors.push(err.message));
  page.on('request', request => { if (new URL(request.url()).pathname.startsWith('/api/')) errors.push(request.url()); });
  const button = (label, inside = page) => inside.getByRole('button', { name: label, exact: true });
  const click = (label, inside = page) => button(label, inside).click();
  const see = (label, inside = page) => inside.getByText(label, { exact: true }).waitFor({ state: 'visible' });
  const select = async (label, value) => {
    await page.getByRole('combobox', { name: label, exact: true }).click();
    await page.getByRole('option', { name: value, exact: true }).click();
  };
  const report = () => page.getByRole('region', { name: 'Веб', exact: true });
  const field = () => page.getByRole('region', { name: 'BHS.CRG Field', exact: true });
  const edit = (id = 'L1', where = report()) => click('Изменить строку', where.getByTestId(`row-${id}`));
  const erase = async (where, approve) => {
    await click('Удалить', where.getByTestId('row-L1'));
    const dialog = page.getByRole('dialog');
    await dialog.getByText(/Задание З-184 потеряет факт.*Фото/).waitFor();
    await click(approve ? 'Удалить строку' : 'Отмена', dialog);
    await dialog.waitFor({ state: 'hidden' });
  };
  const save = async (variant, where, repair) => {
    const mobile = where === field;
    const scope = where();
    if (variant === 'c') {
      await click('Сверить изменения', scope);
      await see('Шаг 2 из 2 · Сверка состава', scope);
    }
    await click(mobile ? 'Сохранить на устройстве' : 'Сохранить отчёт', scope);
    if (repair && variant !== 'c') {
      await click(mobile ? 'Поставить в очередь' : 'Сохранить и вернуть в приёмку', page.getByRole('dialog'));
    }
  };
  for (const variant of ['a', 'b', 'c']) {
    await page.goto(`${root}/?section=mockups&project=work-66-report-editing&page=${variant}`);
    const catalogFrame = page.frameLocator('iframe[title*="WORK-66"]');
    await catalogFrame.getByRole('heading', { name: 'Исправление сменного отчёта' }).waitFor({ timeout: 30000 });

    await page.goto(`${root}/work66.html?page=${variant}`);
    const web = report();
    await click('Исправить отчёт', web);
    await see('Изменение состава вернёт этот отчёт в приёмку. Стройка, дата и смена не меняются.', web);
    await erase(web, false);
    await edit();
    await select('Вид работы', 'Монтаж светильника');
    await web.getByText(/связь с заданием З-184 будет снята/).waitFor();
    await click('Применить к строке', web);
    await see('Укажите вариант работы.', web);
    await select('Вариант работы', 'Накладной');
    await web.getByRole('textbox', { name: 'Объём, шт.' }).fill('3');
    await click('Применить к строке', web);
    await save(variant, report, true);
    await see('Подан · вер. 8', web);
    await see('Изменение принятого', web);
    await see('Ручная строка · Фото: 2', web.getByTestId('row-L1'));
    await select('Отчёт для проверки', 'Возвращён · открытый период');
    await click('Редактировать отчёт', web);
    await erase(web, true);
    await save(variant, report, false);
    await see('Возвращён · вер. 8', web);
    assert.equal(await web.getByTestId('row-L1').count(), 0);
    await select('Отчёт для проверки', 'Принят · закрытый период');
    await web.getByText(/Период закрыт. Обычная правка недоступна/).waitFor();
    assert.equal(await button('Исправить отчёт', web).count(), 0);

    // Check an offline operation, reload, rejection, and the original accepted status.
    await page.goto(`${root}/work66.html?page=${variant}&client=field`);
    const mobile = field();
    assert.ok((await mobile.boundingBox())?.width <= 391);
    await click('Исправить отчёт', mobile);
    await edit('L1', mobile);
    await select('Вид работы', 'Монтаж светильника');
    await mobile.getByText(/связь с заданием З-184 будет снята/).waitFor();
    await select('Вариант работы', 'Встраиваемый');
    await mobile.getByRole('textbox', { name: 'Объём, шт.' }).fill('3');
    await click('Применить к строке', mobile);
    await save(variant, field, true);
    await select('Ответ при синхронизации', 'В сети · доставка пройдёт');
    await click('Открыть очередь', mobile);
    await click('Синхронизировать', mobile);
    await see('Подан · вер. 8', mobile);
    await see('Ручная строка · Фото: 2', mobile.getByTestId('row-L1'));

    await click('Сбросить пример');
    await click('Исправить отчёт', mobile);
    await erase(mobile, true);
    await save(variant, field, true);
    await see('Принят · вер. 7', mobile);
    await page.reload();
    await see('Сохранено на устройстве. Ожидает отправки.', mobile);
    await click('Открыть очередь', mobile);
    await see('Нет сети. Для отправки восстановите связь.', mobile);
    await select('Ответ при синхронизации', 'В сети · период закрылся');
    await click('Синхронизировать', mobile);
    await see('Отказ · период закрыт', mobile);
    await click('Посмотреть сохранённый ввод', mobile);
    await see('Ваш сохранённый состав', mobile);
    assert.equal(await mobile.getByText('Прокладка кабеля', { exact: true }).count(), 0);
    await see('Принят · вер. 7', mobile);

    await click('Сбросить пример');
    await click('Исправить отчёт', mobile);
    await erase(mobile, true);
    await save(variant, field, true);
    await select('Ответ при синхронизации', 'В сети · другая версия отчёта');
    await click('Открыть очередь', mobile);
    await click('Синхронизировать', mobile);
    await click('Перечитать и сравнить', mobile);
    await see('Дополнительная запись менеджера', mobile);
    await click('Продолжить с моими изменениями', mobile);
    assert.equal(await mobile.getByTestId('row-L1').count(), 0);
    await save(variant, field, true);
    await click('Открыть очередь', mobile);
    await click('Синхронизировать', mobile);
    await see('Подан · вер. 9', mobile);
    await see('Изменение принятого', mobile);
    assert.equal(await mobile.getByTestId('row-L1').count(), 0);

    for (const isField of [false, true]) {
      const area = isField ? mobile : web;
      await click(isField ? 'Field' : 'Веб');
      await select('Отчёт для проверки', 'Подан · открытый период');
      await click('Редактировать отчёт', area);
      await click('Добавить работу', area);
      await area.getByRole('textbox', { name: 'Объём, компл.' }).fill('2');
      await click('Применить к строке', area);
      await see('Выберите раздел или «По стройке в целом».', area);
      await select('Уровень работы', 'По стройке в целом');
      await click('Применить к строке', area);
      await edit('L2', area);
      assert.match(await area.getByRole('combobox', { name: 'Уровень работы', exact: true }).innerText(), /По стройке в целом/);
      await click('Назад к строкам', area);
      await click('Из задания · Корпус 2', area);
      assert.match(await area.getByRole('combobox', { name: 'Уровень работы', exact: true }).innerText(), /Корпус 2/);
      await click('Применить к строке', area);
      await click('Из задания · вся стройка', area);
      await click('Применить к строке', area);
      await see('Задание З-186', area);
      await select('Отчёт для проверки', 'Подан · стройка без разделов');
      await click('Редактировать отчёт', area);
      await click('Добавить работу', area);
      assert.equal(await area.getByRole('combobox', { name: 'Уровень работы', exact: true }).count(), 0);
      await see('По стройке в целом · у стройки нет разделов', area);
      await area.getByRole('textbox', { name: 'Объём, компл.' }).fill('2');
      await click('Применить к строке', area);
      await see('По стройке в целом · 2 компл.', area);
      await save(variant, isField ? field : report, false);
      if (isField) {
        await select('Ответ при синхронизации', 'В сети · доставка пройдёт');
        await click('Открыть очередь', area);
        await click('Синхронизировать', area);
      }
      await see('Подан · вер. 8', area);
    }
    await click('Сбросить пример');
    await page.evaluate(() => {
      Object.keys(localStorage).filter(key => key.startsWith('work66/')).forEach(key => localStorage.removeItem(key));
    });
    await page.setViewportSize({ width: 390, height: 844 });
    await page.goto(`${root}/work66.html?page=${variant}&client=field&theme=dark`);
    await see('Принят · вер. 7', field());
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth), 390);
    await page.setViewportSize({ width: 1450, height: 900 });
    await page.evaluate(() => {
      Object.keys(localStorage).filter(key => key.startsWith('work66/')).forEach(key => localStorage.removeItem(key));
    });
    console.log(`WORK-66 ${variant}: каталог, веб, Field, уровни, очередь, отказ и конфликт прошли`);
  }
  assert.deepEqual(errors, []);
} finally {
  await browser.close();
}
