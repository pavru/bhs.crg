import assert from 'node:assert/strict';
import { BASE, callApiOk } from './harness.mjs';

const LONG_CODE = 'work.report.review';
const SHORT_CODE = 'core.files.use';

async function assertPermissionRow(row, permission, context) {
  const mark = row.locator('input[type="checkbox"] + span[aria-hidden="true"]');
  const size = await mark.evaluate(element => {
    const { width, height } = element.getBoundingClientRect();
    return `${width}×${height}`;
  });
  assert.equal(size, '18×18', `${context}, ${permission.code}: размер видимой отметки`);

  const text = row.getByText(permission.gives, { exact: true }).locator('..');
  assert.equal(await text.getByText(`Открывает доступ: ${permission.opens}`, { exact: true }).isVisible(), true);
  assert.equal(await text.getByText(permission.code, { exact: true }).isVisible(), true);
  assert.equal(await text.evaluate(element => {
    const range = document.createRange();
    range.selectNodeContents(element);
    const rowBounds = element.closest('label').getBoundingClientRect();
    return Array.from(range.getClientRects()).every(rect => rect.left >= rowBounds.left
      && rect.right <= Math.min(rowBounds.right, document.documentElement.clientWidth) + 0.5);
  }), true, `${context}, ${permission.code}: текст вышел за границы строки`);
}

async function assertPermissionInteraction(page, row, permission) {
  const box = row.getByRole('checkbox');
  const initial = await box.isChecked();

  await row.getByText(permission.gives, { exact: true }).click();
  assert.equal(await box.isChecked(), !initial, 'щелчок по подписи переключает право');
  await box.click();
  assert.equal(await box.isChecked(), initial, 'щелчок по флажку переключает право обратно');

  await page.keyboard.press('Shift+Tab');
  assert.equal(await box.evaluate(element => element === document.activeElement), false);
  await page.keyboard.press('Tab');
  assert.equal(await box.evaluate(element => {
    const style = getComputedStyle(element);
    return element === document.activeElement && element.matches(':focus-visible')
      && style.outlineStyle === 'solid' && parseFloat(style.outlineWidth) > 0;
  }), true, 'Tab переводит фокус на флажок и показывает кольцо');
  await page.keyboard.press('Space');
  assert.equal(await box.isChecked(), !initial, 'Space переключает право');
  await page.getByRole('button', { name: 'Отменить', exact: true }).click();
  assert.equal(await box.isChecked(), initial, 'отмена восстанавливает состав роли');
}

export async function checkRolePermissionCheckboxes(page, check) {
  const viewport = page.viewportSize();
  const nav = page.getByTestId('ld-nav');
  const detail = page.getByTestId('ld-detail');
  const role = title => nav.getByRole('button').filter({ has: page.getByText(title, { exact: true }) });
  const row = code => detail.locator('label').filter({ has: page.getByText(code, { exact: true }) });
  const back = page.getByRole('button', { name: 'К списку', exact: true });

  let permissions;
  await check('role-permission-checkbox-fixtures', async () => {
    const catalog = await callApiOk(page, 'GET', '/roles/permissions');
    const entries = catalog.flatMap(group => group.permissions);
    const long = entries.find(permission => permission.code === LONG_CODE);
    const short = entries.find(permission => permission.code === SHORT_CODE);
    assert.ok(long && short, 'в справочнике должны быть права Work и ядра для проверки');
    assert.ok(long.opens.length > short.opens.length, 'нужны длинное и короткое пояснения');
    permissions = { long, short };
  });
  if (!permissions) return;

  try {
    for (const width of [320, 375, 1280]) {
      for (const colorScheme of ['light', 'dark']) {
        const context = `${width}px-${colorScheme}`;
        await check(`role-permission-checkbox-${context}`, async () => {
          await page.setViewportSize({ width, height: viewport.height });
          await page.emulateMedia({ colorScheme });
          await page.goto(`${BASE}/roles`);
          await role('Бухгалтер').click();
          await page.locator(`html[data-theme="${colorScheme}"]`).waitFor({ state: 'attached' });
          await page.evaluate(() => document.fonts.ready);

          const editable = await Promise.allSettled([
            assertPermissionRow(row(LONG_CODE), permissions.long, context),
            assertPermissionRow(row(SHORT_CODE), permissions.short, context),
          ]);
          const mismatches = editable.filter(result => result.status === 'rejected');
          assert.equal(mismatches.length, 0, mismatches.map(result => result.reason.message).join('\n'));
          await assertPermissionInteraction(page, row(LONG_CODE), permissions.long);

          if (await back.isVisible()) await back.click();
          await role('Администратор').click();
          await assertPermissionRow(row(LONG_CODE), permissions.long, context);
          const locked = row(LONG_CODE).getByRole('checkbox');
          assert.equal(await locked.isDisabled(), true);
          assert.equal(await locked.isChecked(), true);
          await row(LONG_CODE).getByText(permissions.long.gives, { exact: true }).click({ force: true });
          assert.equal(await locked.isChecked(), true, 'подпись заблокированного права не переключает его');
          // На широком экране к деталям ведёт Tab после последней роли в списке.
          await (await back.isVisible() ? back : nav.getByRole('button').last()).focus();
          await page.keyboard.press('Tab');
          assert.equal(await detail.getByRole('checkbox').evaluateAll(boxes =>
            boxes.includes(document.activeElement)), false, 'Tab пропускает заблокированные флажки');
        });
      }
    }
  } finally {
    await page.setViewportSize(viewport);
    await page.emulateMedia({ colorScheme: null });
  }
}
