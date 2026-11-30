import { BASE, clickAt, login, pageApi, pickOption, setPanels, takePanels } from './harness.mjs';

const partOf = page => page.getByRole('region', { name: 'Разноска', exact: true });
const collapsed = part => part.getByRole('button', { name: 'Развернуть «Разноска»', exact: true });
const expanded = part => part.getByRole('button', { name: 'Свернуть «Разноска»', exact: true });

async function targetText(part, expected) {
  const button = collapsed(part);
  await button.waitFor({ timeout: 10_000 });
  const descriptionId = await button.getAttribute('aria-describedby');
  if (!descriptionId) throw new Error('у свёрнутой «Разноски» нет доступного итога');
  const summary = part.locator(`[id="${descriptionId}"]`);
  for (const name of expected) await summary.getByText(name, { exact: true }).waitFor({ timeout: 5000 });
  return summary;
}

async function makeReaderInvoice(h) {
  const known = await h.api('GET', '/constructions');
  const names = ['Реконструкция распределительной подстанции и кабельных линий на Северной набережной',
    'Производственно-складской комплекс на Транспортной'];
  const sites = [];
  for (const name of names) sites.push(known.find(site => site.name === name) ?? await h.api('POST', '/constructions', { name }));
  const articleName = 'Склад прогона свёрнутой разноски';
  const article = (await h.api('GET', '/costs/articles')).find(item => item.name === articleName)
    ?? await h.api('POST', '/costs/articles', { name: articleName });
  const types = await h.api('GET', '/document-types');
  const nomenclature = types.find(type => (typeof type.schema === 'string' ? JSON.parse(type.schema) : type.schema)
    ?.tags?.includes('role.nomenclature'));
  if (!nomenclature) throw new Error('справочника номенклатуры нет в посеве');
  const position = await h.api('POST', '/common-data', { displayName: `Кабель свёрнутой разноски ${h.stamp}`,
    compositeTypeId: nomenclature.id, data: '{}', scope: 'System', scopeId: null, aliases: [] });
  const [payer] = await h.api('GET', '/costs/organizations?purpose=choice');
  const created = await h.api('POST', '/costs/invoices', { requisites: { ...h.requisites(`СЧ-Р${h.stamp}`, 'Итог разноски'),
    'Плательщик': { $ref: 'catalog', entryId: payer.id } } });
  const path = `/costs/invoices/${created.id}`;
  const invoice = await h.api('PUT', `${path}/lines`, { lines: [{ supplierText: 'Кабель', unit: 'м', quantity: 3,
    price: 14_000, nomenclature: { $ref: 'catalog', entryId: position.id } }] });
  await h.api('PUT', `${path}/lines/${invoice.lines[0].id}/allocation`, { parts: [
    ...sites.map(site => ({ construction: site.id, quantity: 1 })), { article: article.id, quantity: 1 },
  ] });
  await h.attachScan(created.id);
  await h.api('POST', `${path}/parsed`);
  return { id: created.id, names, articleName };
}

export async function invoiceAllocationSummaryChecks(page, check, h) {
  await check('итог разноски: читатель видит названия из ответа счёта на ноутбуке с файлом и на телефоне', async () => {
    const { id, names, articleName } = await makeReaderInvoice(h);
    const reader = await page.context().browser().newPage({ viewport: { width: 1536, height: 800 } });
    try {
      await login(reader, process.env.SMOKE_READER_EMAIL || 'ruk@bhs.local', process.env.SMOKE_USER_PASSWORD || 'Demo12345!');
      const panels = await takePanels(reader);
      try {
        await setPanels(reader, { invoiceFile: 'open' });
        const invoice = await pageApi(reader)('GET', `/costs/invoices/${id}`);
        const parts = invoice.lines[0].allocation.parts;
        if (!invoice.allocation.allocated || parts[0]?.constructionName !== names[0]
          || parts[1]?.constructionName !== names[1] || parts[2]?.articleName !== articleName)
          throw new Error('ответ счёта не содержит сохранённую разноску на две стройки и статью');

        for (const [width, height] of [[1536, 800], [1366, 650], [390, 844]]) {
          await reader.setViewportSize({ width, height });
          await reader.goto(`${h.BASE}/invoices?invoice=${id}`);
          const part = partOf(reader);
          const summary = await targetText(part, ['Стройки', names.join(' · '), 'Вне строек', articleName]);
          if (width === 1366) await reader.getByRole('complementary', { name: 'Файл счёта' }).waitFor({ timeout: 5000 });
          if (await reader.getByRole('button', { name: 'Изменить', exact: true }).count())
            throw new Error('у читателя есть действие правки счёта');
          const overflow = await summary.evaluate(el => el.scrollWidth > el.clientWidth + 1 || document.documentElement.scrollWidth > innerWidth + 1);
          if (overflow) throw new Error(`итог разноски шире карточки при ${width}×${height}`);

          await collapsed(part).focus();
          if (!(await collapsed(part).evaluate(el => el === document.activeElement))) throw new Error('шапка без фокуса');
          await reader.keyboard.press('Enter');
          await expanded(part).waitFor();
          await reader.keyboard.press('Space');
          await collapsed(part).waitFor();
          await clickAt(reader, summary.getByText(articleName, { exact: true }));
          await expanded(part).waitFor();
        }
      } finally {
        await setPanels(reader, panels);
      }
    } finally {
      await reader.close();
    }
  });
}

export async function allocationSummaryWriteChecks(page, check, { api, invoice, sites, stamp }) {
  await check('итог разноски: прежние цели до записи, новые после записи', async () => {
    const id = await invoice(`МТР-И-${stamp}`, [{ supplierText: 'Кабель сводки', quantity: 2, price: 500 }], 1000);
    const path = `/costs/invoices/${id}`;
    const view = await api('GET', path);
    const original = sites.slice(0, 2);
    const replacement = sites[2];
    await api('PUT', `${path}/allocation`, {
      lines: [{ line: view.lines[0].id, parts: original.map(site => ({ construction: site.id, quantity: 1 })) }],
      document: [], stamp: view.allocation.stamp,
    });
    await page.goto(`${BASE}/invoices?invoice=${id}`);
    const part = partOf(page);
    const oldText = original.map(site => site.name).join(' · ');
    await targetText(part, [oldText]);

    const matrix = page.getByRole('dialog', { name: 'Разноска по объектам' });
    const apply = matrix.getByRole('button', { name: 'Применить', exact: true });
    const close = matrix.getByRole('button', { name: 'Закрыть', exact: true });
    async function preview() {
      await collapsed(part).click();
      await pickOption(part.getByLabel('Объект счёта', { exact: true }), replacement.name);
      await apply.waitFor();
      const saved = await api('GET', path);
      if (saved.lines[0].allocation.parts.map(item => item.constructionName).join(' · ') !== oldText)
        throw new Error('предпросмотр заменил сохранённые цели');
    }

    await preview();
    await close.click();
    await page.getByRole('alertdialog', { name: 'Закрыть без сохранения?' })
      .getByRole('button', { name: 'Закрыть', exact: true }).click();
    await matrix.waitFor({ state: 'hidden' });
    await expanded(part).click();
    await targetText(part, [oldText]);

    await preview();
    const write = page.waitForResponse(r => r.url().endsWith(`${path}/allocation`) && r.request().method() === 'PUT');
    await apply.click();
    if (!(await write).ok()) throw new Error('запись разноски отказала');
    await apply.waitFor({ state: 'hidden' });
    await close.click();
    await matrix.waitFor({ state: 'hidden' });
    await expanded(part).click();
    const summary = await targetText(part, [replacement.name]);
    if ((await summary.innerText()).includes(original[0].name)) throw new Error('сводка оставила прежнюю стройку');
  });
}
