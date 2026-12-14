import {launchBrowser} from '../../e2e/harness.mjs'
const root = process.env.CATALOG_URL ?? 'http://127.0.0.1:5265'
const browser=await launchBrowser()
try{
 const p=await browser.newPage({viewport:{width:1366,height:850}})
 p.on('pageerror',e=>console.log(e.message))
 p.setDefaultTimeout(12000)
 const click=async(name)=>p.getByRole('button',{name,exact:true}).first().click()
 const pick=async(name)=>{await p.getByRole('combobox',{name:'Связь Field'}).click();await p.getByRole('option',{name,exact:true}).click()}
 for(const id of ['a','b','c']){
 await p.goto(root+'/work65.html?page='+id+'&client=field')
 await p.locator('.w63-field').waitFor({timeout:30000})
 await pick('Без сети')
 await click(id==='c'?'Выбрать работу':'Перенести в отчёт')
 if(id==='c') await click('Далее · выбрано 1')
 await p.getByLabel('Часы вне проекта',{exact:true}).fill('2')
 if(id==='c') await click('Проверить отчёт')
 await click('Подать при появлении сети')
 await click('Выдача')
 await click('Отменить задание')
 await p.getByRole('dialog').or(p.getByRole('alertdialog')).getByRole('button',{name:'Отменить задание',exact:true}).click()
 await click('Field')
 await pick('Отказ · нет поддержки обмена')
 await click('Задания')
 await p.locator('.w63-field').getByText('Отменено · перенос недоступен',{exact:true}).waitFor()
 await click('Связь · 1')
 await click('Доставить')
 await p.getByText(/Ввод и операция сохранены/).waitFor()
 await pick('В сети')
 await click('Повторить доставку')
 await click('Приёмка')
 if(id==='c')await p.getByRole('button',{name:/Иван Соколов/}).click()
 await p.locator('.w63-web:visible').getByText(/Задание отменено/).waitFor()
 await click('Принять отчёт')
 await click('Сводка')
 await p.getByText('8 ч',{exact:true}).waitFor()
 console.log(id+' OK')
 }
} finally{await browser.close()}
