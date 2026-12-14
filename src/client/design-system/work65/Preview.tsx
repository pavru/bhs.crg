import { useState, useEffect } from 'react'
import { Button, LinkButton } from '@/shared/ui/Button'
import { Card } from '@/shared/ui/Card'
import { ConfirmDialog } from '@/shared/ui/ConfirmDialog'
import { Pick } from './Fields'
import { Manager, Review, Summary } from './Office'
import { Worker } from './Worker'
import { initial, roles, people, variants, replies, type Demo } from './model'
import '../work63/preview.css'
import './preview.css'

const params=new URLSearchParams(location.search)
const page=params.get('page')??''
const variant=variants.find(v=>v[0]===page)
const storage='work65-demo-1/'+page
function load():Demo{
  try{return JSON.parse(localStorage.getItem(storage)??'null')??initial()}catch{return initial()}
}
export function Preview({theme}:{theme:'light'|'dark'}){
  const [d,update]=useState(load)
  const [role,pick]=useState(Math.max(0,['manager','web','field','review','summary'].indexOf(params.get('client')??'')))
  const [person,setPerson]=useState(0)
  const [reply,setReply]=useState(0)
  const [mode,ask]=useState('')
  const [reset,setReset]=useState(0)
  useEffect(()=>{if(variant)localStorage.setItem(storage,JSON.stringify(d))},[d])
  const href=(id:string,client='manager')=>'?page='+id+'&client='+client+'&theme='+theme
  const head=<header className="w63-top">
    <div><p className="text-label-large text-primary">BHS.CRG UI · WORK-65</p>
      <h1 className="text-headline-medium">{variant?page.toUpperCase()+' · '+variant[1]:'Внепроектные работы'}</h1></div>
    <div className="w63-actions">
      {variant&&<a href={'?theme='+theme} className="text-primary text-label-large">Все варианты</a>}
      <a href={'?'+new URLSearchParams({...Object.fromEntries(params),theme:theme==='light'?'dark':'light'})} className="text-primary text-label-large">{theme==='light'?'Тёмная тема':'Светлая тема'}</a>
      <LinkButton href="/?section=mockups&project=work-65-non-project-reports">В каталог</LinkButton>
    </div>
  </header>
  if(!variant)return <main className="w63-preview">{head}
    <div className="w63-stack">
      <h2 className="text-title-large">Как монтажнику собрать один отчёт за смену?</h2>
      <p className="w63-muted">Попробуйте три маршрута в вебе и Field. Во всех примерах Ивану выдали два задания на 13 декабря. По стройке уже принято 6 часов.</p>
      <div className="w63-cards">{variants.map(([id,name,note])=><Card key={id} title={id.toUpperCase()+' · '+name} variant="outlined">
        <div className="w63-stack">
          <div className={'w65-map map-'+id} aria-hidden="true">{(id==='a'?['Задания','Отчёт смены']:id==='b'?['Задание · факт','Часы за смену']:['1 Работы','2 Факт','3 Итог']).map(s=><span key={s}>{s}</span>)}</div>
          <p className="w65-note">{note}</p>
          <div className="w63-actions"><a className="w65-link" href={href(id)}>Открыть веб</a><a className="w65-link secondary" href={href(id,'field')}>Field</a></div>
        </div></Card>)}</div>
      <Card title="Что проверить" variant="filled"><div className="w63-stack">
        <p>Выдайте работу, перенесите её в «Моих заданиях» и добавьте собственную строку. Укажите 2 часа за весь отчёт. После приёмки сводка покажет 8 часов.</p>
        <p>В Field сохраните факт без сети, отмените задание у менеджера и вернитесь к очереди. Смоделируйте отказ и повторите доставку в сети.</p>
      </div></Card>
      <p className="w63-muted">Данные вымышлены и хранятся отдельно для каждого варианта в этом браузере. Веб использует компоненты BHS.CRG. Field показан в браузере с цветами Android-приложения и его нижней навигацией.</p>
    </div>
  </main>
  const worker={d,update,page,theme,reply,person}
  return <main className="w63-preview">{head}<div className="w63-layout">
    <aside className="w63-controls w63-stack">
      <nav className="w63-actions" aria-label="Варианты">{variants.map(([id])=><a key={id} href={href(id,['manager','web','field','review','summary'][role])}
        className={'w65-link '+(page===id?'':'secondary')} aria-current={page===id?'page':undefined}>{id.toUpperCase()}</a>)}</nav>
      <p className="w63-muted">{variant[2]}</p>
      <div role="group" className="w63-list" aria-label="Экран макета">{roles.map((name,i)=><Button key={i} variant={role===i?'filled':'text'} aria-pressed={i===role} onClick={()=>pick(i)}>{name}</Button>)}</div>
      {(role===1||role===2)&&<Pick title="Монтажник" value={person} items={people} onPick={setPerson}/>}
      {role===2&&<Pick title="Связь Field" items={replies} value={reply} onPick={next=>{if(next===1)update({...d,snapshot:d.tasks});setReply(next)}}/>}
      <details className="w63-example"><summary>Как проверить отмену</summary>
        <ol><li>В Field выберите «Без сети», перенесите ВП-41, введите 2 часа и нажмите «Подать при появлении сети».</li>
          <li>В «Выдаче» отмените ВП-41. Вернитесь в Field и выберите отказ обмена.</li>
          <li>В разделе «Связь» нажмите «Доставить». Выберите «В сети», повторите и проверьте отметку в приёмке.</li></ol></details>
      <div className="w63-list"><p className="text-label-large">Загрузить пример</p>
        <Button variant="outlined" onClick={()=>ask('review')}>На приёмке</Button>
        <Button variant="outlined" onClick={()=>ask('accepted')}>Принято · 8 часов</Button>
        <Button variant="text" onClick={()=>ask('empty')}>Сбросить пример</Button>
      </div>
    </aside>
    <div className="w63-stage" key={reset}>
      {role===0&&<div className="w63-app w63-web"><header className="w63-appbar">Учёт работ · Выдача</header><div className="w63-content"><Manager {...worker}/></div></div>}
      <div hidden={role!==1}><Worker key={'web'+person} {...worker} field={false}/></div>
      <div hidden={role!==2}><Worker key={'field'+person} {...worker} field/></div>
      {role>=3&&<div className="w63-app w63-web"><header className="w63-appbar">Учёт работ · {roles[role]}</header>
        <div className="w63-content">{role===3?<Review {...worker}/>:<Summary d={d}/>}</div></div>}
    </div>
  </div>
  <ConfirmDialog open={!!mode} onOpenChange={v=>{if(!v)ask('')}} title="Загрузить пример?" description="Текущие задания, отчёты и очередь этого варианта будут заменены." confirmLabel="Загрузить" onConfirm={()=>{
    update(initial(mode));setReset(reset+1);setReply(0);setPerson(0);pick(mode==='empty'?0:mode==='review'?3:4);ask('')
  }}/>
  </main>
}
