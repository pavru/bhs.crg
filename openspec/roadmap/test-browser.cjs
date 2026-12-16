const { chromium } = require(require.resolve('playwright', { paths: [process.cwd() + '/docs/tools'] }));
const { fileURLToPath, pathToFileURL } = require('node:url');
const { existsSync, readFileSync } = require('node:fs');
const assert = require('node:assert/strict');
(async()=>{
 const browser=await chromium.launch({...(process.env.CHROME_PATH ? {executablePath:process.env.CHROME_PATH} : {channel:'chrome'}),headless:true,args:['--no-sandbox']});
 const page=await browser.newPage({viewport:{width:1440,height:1050}});
 const errors=[];page.on('pageerror',e=>errors.push(e.message));
 const url=pathToFileURL(process.cwd()+'/openspec/roadmap/dist/roadmap-3-4.html').href;
 await page.goto(url);
 await page.getByRole('heading', {name:'Дорожная карта этапов 3–4', exact:true}).waitFor();
 const original=JSON.parse(readFileSync('openspec/roadmap/claude-marks.json','utf8')).marks;
 const payload=await page.locator('#data').textContent().then(JSON.parse);
 assert.deepEqual(payload.claudeMarks,original);
 const partCount=Object.values(payload.changes).reduce((n,c)=>n+(c.milestones||[]).length,0);
 assert.equal(await page.locator('[data-milestone]').count(),partCount);
 for(const c of Object.values(payload.changes)) for(const p of c.milestones||[]) assert.equal(await page.locator('[data-milestone="'+p.id+'"]').getAttribute('data-state'),p.state);
 assert.equal(await page.locator('time.who').count(),453);
 for(const key of Object.keys(original)) {
  assert(await page.locator('[data-key="'+key+'"]').count()>0,key+' missing');
 }
 const oldWork = page.locator('#s-work-00-epic_5_6');
 const followup = page.locator('#s-work-25-1-isolation-test-controls_change');
 const epicArchive = page.locator('#s-work-00-epic_archive');
 assert.match(await epicArchive.innerText(), /Зонтик архивирован · 37\/37/);
 assert.match(await oldWork.innerText(), /Change архивирован · 12\/15/);
 assert.match(await oldWork.innerText(), /Остаток закрыт \(3\/3\)/);
 assert.match(await followup.innerText(), /Change архивирован · 12\/12/);
 for (const row of [epicArchive, oldWork, followup]) {
  const href = await row.getByRole('link', {name: 'Открыть архив', exact: true}).getAttribute('href');
  assert(existsSync(fileURLToPath(new URL(href, url))), href);
 }
 const archivedEpicLinks = await page.locator('#tracks a[href*="2026-11-27-work-00-epic"]').evaluateAll(nodes => nodes.map(a => a.href));
 for (const href of archivedEpicLinks) assert(existsSync(fileURLToPath(href)), href);
 await page.locator('#q').fill('work-25-roles-e2e-violation');
 await oldWork.locator('.task-list > summary').first().click();
 const originalTask = oldWork.locator('#s-work-25-roles-e2e-violation_1_1');
 assert.equal(await originalTask.getByRole('checkbox').isChecked(), false);
 assert.match(await originalTask.innerText(), /Выполнено в отдельном change/);
 await oldWork.screenshot({path:'openspec/roadmap/dist/roadmap-work25.png'});
 await originalTask.getByRole('button', {name: 'Work-25.1', exact: true}).click();
 assert.equal(await page.locator('#q').inputValue(), '');
 assert.equal(await page.evaluate(() => document.activeElement.id), 's-work-25-1-isolation-test-controls_1_1');
 assert(await followup.locator('.task-list').first().evaluate(el => el.open));
 await page.locator('#f-open').click();
 assert.equal(await oldWork.count(), 0);
 assert.equal(await followup.count(), 0);
 await page.locator('#f-all').click();
 const panel=page.locator('[data-milestone="work-18-crew#2"]');
 const server=page.locator('[data-milestone="work-18-crew#1"]');
 assert.equal(await server.getAttribute('data-state'),payload.changes['work-18-crew'].milestones[0].state);
 assert.equal(await panel.getAttribute('data-state'),payload.changes['work-18-crew'].milestones[1].state);
 const nextIds=await page.locator('#summary [data-goto]').evaluateAll(nodes=>nodes.map(n=>n.dataset.goto));
 const allParts=Object.values(payload.changes).flatMap(c=>c.milestones||[]);
 assert(nextIds.every(id=>['ready','partial'].includes(allParts.find(p=>p.id===id).state)));
 await page.locator('#q').fill('work-18-crew');
 assert.equal(await page.locator('#s-work-00-epic_4_3 [data-milestone]').count(),2);
 await page.locator('#s-work-00-epic_4_3').screenshot({path:'openspec/roadmap/dist/roadmap-a-work18.png'});
 const condition=panel.locator('.conditions li').filter({hasText:'work-21-review-ui / PR 2: задачи выполнены'});
 await condition.evaluate(el=>{for(let p=el.parentElement;p;p=p.parentElement) if(p.tagName==='DETAILS') p.open=true;});
 await condition.getByRole('button',{name:'Открыть условие',exact:true}).click();
 assert.equal(await page.locator('#q').inputValue(),'');
 assert.equal(await page.evaluate(()=>document.activeElement.id),'s-work-21-review-ui_2');
 await page.locator('#f-ready').click();
 const states=await page.locator('[data-milestone]').evaluateAll(nodes=>nodes.map(n=>n.dataset.state));
 assert(states.every(s=>s==='ready'||s==='partial'));
 await page.locator('#f-waiting').click();
 const waiting=await page.locator('[data-milestone]').evaluateAll(nodes=>nodes.map(n=>n.dataset.state));
 assert(waiting.every(s=>['waiting','unknown','partial'].includes(s)));
 await page.locator('#q').fill('work-18-crew');
 await page.locator('#f-all').click();
 await server.locator('.task-list > summary').click();
 assert.equal(await server.locator('.task-list').getAttribute('open'),'');
 await page.reload();
 // Search is temporary, disclosure preference persists across reload.
 assert.equal(await page.locator('[data-milestone="work-18-crew#1"] .task-list').getAttribute('open'),'');
 await page.locator('#collapse').click();
 assert.equal(await page.locator('details[open]').count(),0);
 await page.locator('#f-open').click();
 assert.equal(await page.locator('[data-milestone][data-state="done"]').count(),0);
 await page.locator('#q').fill('нет-такой-задачи-123');
 await page.getByText('Нет вех под условия отбора.',{exact:false}).waitFor();
 await page.locator('#q').fill('work-19-period-closure');
 await page.locator('#f-all').click();
 await page.screenshot({path:'openspec/roadmap/dist/roadmap-a-work19.png',fullPage:true});
 const light=await page.locator('html').evaluate(el=>getComputedStyle(el).getPropertyValue('--sheet').trim());
 await page.emulateMedia({colorScheme:'dark'});
 const dark=await page.locator('html').evaluate(el=>getComputedStyle(el).getPropertyValue('--sheet').trim());
 assert(dark && dark!==light);
 await page.screenshot({path:'openspec/roadmap/dist/roadmap-a-dark.png',fullPage:true});
 await page.setViewportSize({width:390,height:844});
 assert(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth),'page overflows mobile');
 await page.screenshot({path:'openspec/roadmap/dist/roadmap-a-mobile.png',fullPage:true});
 await page.goto(pathToFileURL(process.cwd()+'/openspec/roadmap/dist/roadmap-5.html').href);
 await page.getByRole('heading', {name:'Дорожная карта этапа 5', exact:true}).waitFor();
 const mobileData = await page.locator('#data').textContent().then(JSON.parse);
 const mobileParts = Object.values(mobileData.changes).flatMap(change => change.milestones || []);
 assert.equal(await page.locator('[data-milestone]').count(), mobileParts.length);
 await page.locator('#q').fill('mob-06-offline-entry');
 const room = page.locator('[data-milestone="mob-06-offline-entry#1"]');
 await room.locator('.conditions').getByRole('button', {name:'Открыть условие',includeHidden:true}).first()
   .evaluate(el=>{for(let p=el.parentElement;p;p=p.parentElement) if(p.tagName==='DETAILS') p.open=true; el.click()});
 assert.equal(await page.evaluate(()=>document.activeElement.id), 's-mob-00-epic_0_1');
 assert.equal(await page.locator('#q').inputValue(), '');
 await page.locator('#f-waiting').click();
 assert.equal(await page.locator('[data-milestone]').count(),
   mobileParts.filter(part => ['waiting','unknown','partial'].includes(part.state)).length);
 assert(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth),'stage 5 overflows mobile');
 await page.goto(pathToFileURL(process.cwd()+'/openspec/roadmap/dist/roadmap-unf.html').href);
 const unfData = await page.locator('#data').textContent().then(JSON.parse);
 const unfParts = Object.values(unfData.changes).flatMap(change => change.milestones || []);
 assert.equal(await page.locator('[data-milestone]').count(), unfParts.length);
 for (const part of unfParts.filter(part => part.pullRequest)) {
  const row = page.locator(`[data-milestone="${part.id}"]`);
  const number = part.pullRequest.number;
  assert.equal(await row.getByRole('link', {name: `GitHub #${number}`, exact: true}).getAttribute('href'),
    `https://github.com/pavru/bhs.crg/pull/${number}`);
 }
 for (const part of unfParts.filter(part => (part.publishedSteps || part.prSteps).length)) {
  const row = page.locator(`[data-milestone="${part.id}"]`);
  const steps = row.locator('details').filter({hasText: 'Последовательность PR'});
  await steps.locator('summary').click();
  assert.deepEqual(await steps.locator('ol > li').allTextContents(), part.publishedSteps || part.prSteps);
 }
 await page.locator('#f-ready').click();
 assert.equal(await page.locator('[data-milestone]').count(),
   unfParts.filter(part => ['ready','partial'].includes(part.state)).length);
 await page.locator('#f-all').click();
 await page.locator('#q').fill('ONEC-31');
 assert.equal(await page.locator('[data-milestone="unf-09-local-create#2"]').count(), 1);
 assert.equal(await page.locator('[data-milestone="unf-11-schedule#1"]').count(), 0);
 assert(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth),'UNF roadmap overflows mobile');
 await page.locator('#q').fill('');
 const unknown = structuredClone(unfData);
 unknown.archiveStatusUnknown = true;
 const completed = unknown.changes['unf-05-snapshots'];
 completed.archived = false;
 for (const section of completed.sections) for (const task of section.items) task.done = true;
 for (const part of completed.milestones) part.state = 'done';
 const unfHtml = readFileSync('openspec/roadmap/dist/roadmap-unf.html','utf8');
 const renderFixture = data => page.setContent(unfHtml.replace(
   /(<script type="application\/json" id="data">)[\s\S]*?(<\/script>)/,
   (_, start, end) => start + JSON.stringify(data).replace(/</g,'\\u003c') + end));
 await renderFixture(unknown);
 await page.getByText('Статус архивов не проверен.', {exact: false}).waitFor();
 assert.equal(await page.getByText('Осталось архивировать change', {exact: false}).count(), 0);
 unknown.archiveStatusUnknown = false;
 completed.hasUnseenMasterTasks = true;
 await renderFixture(unknown);
 await page.locator('#s-unf-00-epic_2_2')
   .getByText('В origin/master есть незакрытые задачи, которых нет в рабочей копии.', {exact: false}).waitFor();
 assert.equal(await page.getByText('Осталось архивировать change', {exact: false}).count(), 0);
 const stale = structuredClone(unfData);
 const history = stale.changes['unf-12-history'].milestones[1];
 history.publishedWait = {'2.19': ['unf-11-schedule#2E']};
 history.configWait = ['2.20'];
 const catalogs = stale.changes['unf-02-system-catalogs'];
 catalogs.hasObsoleteTasks = true;
 catalogs.sections.flatMap(section => section.items).find(task => task.n === '2.79').obsolete = true;
 const currentCatalogs = catalogs.milestones[1];
 currentCatalogs.state = 'partial';
 await renderFixture(stale);
 await page.locator('[data-milestone="unf-12-history#2"]')
   .getByText('Задача 2.19 ждёт слияния', {exact: false}).waitFor();
 await page.locator('[data-milestone="unf-12-history#2"]')
   .getByText('В origin/master изменились обязательные условия для задач 2.20.', {exact: false}).waitFor();
 const oldTask = page.locator('#s-unf-02-system-catalogs_2_79');
 assert.equal(await oldTask.getByText('В origin/master задача снята или перенесена в другой шаг.').count(), 1);
 await page.locator('#f-ready').click();
 assert.equal(await oldTask.count(), 0);
 await page.locator('#f-all').click();
 const reopened = stale.changes['unf-13-packages'];
 const approval = reopened.sections.flatMap(section => section.items).find(task => task.n === '2.4');
 Object.assign(approval, {done: true, merged: false, reopened: true});
 reopened.milestones[1].reopenedTasks = ['2.4'];
 history.conditions.push({
   change: 'unf-11-schedule', tasks: ['1.3'], unseenTasks: ['1.5'], label: 'Приёмка расписания',
   done: false, source: 'tasks.md', for: ['2.19'], applies: ['2.19'],
 });
 await renderFixture(stale);
 await page.locator('[data-milestone="unf-13-packages#2"]')
   .getByText('В origin/master снова открыты задачи 2.4.', {exact: false}).waitFor();
 assert.equal(await page.locator('#s-unf-13-packages_2_4 input').isChecked(), false);
 await page.locator('[data-milestone="unf-12-history#2"]')
   .getByText('В origin/master открыты задачи 1.5.', {exact: false}).waitFor();
 completed.hasUnseenMasterTasks = false;
 completed.completionWait = 'Итоговая проверка или её предшественники ещё не подтверждены.';
 await renderFixture(unknown);
 await page.locator('#s-unf-00-epic_2_2')
   .getByText(completed.completionWait).waitFor();
 assert.equal(await page.locator('#s-unf-00-epic_2_2')
   .getByText('Осталось архивировать change', {exact: false}).count(), 0);
 assert.deepEqual(errors,[]);
 await browser.close();
 console.log('PASS: PR milestones match OpenSpec; original dates preserved; readiness filters, dependency navigation, disclosure persistence, dark theme and mobile width');
})().catch(e=>{console.error(e);process.exit(1)});
