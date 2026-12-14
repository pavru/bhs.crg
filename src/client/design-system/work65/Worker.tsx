import { newLocalId } from '@/shared/utils/localId'
import { useState, useRef } from 'react'
import { Banner } from '@/shared/ui/Banner'
import { Button } from '@/shared/ui/Button'
import { Card } from '@/shared/ui/Card'
import { DateField } from '@/shared/ui/DateField'
import { Icon } from '@/shared/ui/Icon'
import { List, DateRange, Info, Person } from '@/shared/ui/icons'
import { TextField } from '@/shared/ui/TextField'
import { fieldTheme } from '../work63/field-theme'
import { Facts, Pick, WorkFields } from './Fields'
import { keyFor, label, lineFor, managers, number, people, shifts, reportTitle, today, units, valid, type Demo, type Line, type Report, type Task } from './model'

type Props={d:Demo,update:(d:Demo)=>void,page:string,field:boolean,theme:'light'|'dark',reply:number,person:number}
export function Worker({d,update,page,field,theme,reply,person}:Props){
  const [date,setDate]=useState(today)
  const [shift,setShift]=useState(0)
  const [screen,setScreen]=useState('tasks')
  const [edits,setEdits]=useState<Record<string,Report>>({})
  const [focus,setFocus]=useState('')
  const [message,setMessage]=useState('')
  const [confirm,setConfirm]=useState(false)
  const [review,setReview]=useState(false)
  const content=useRef<HTMLDivElement>(null)
  const key=keyFor({person,date,shift})
  const pending=field?d.queue[key]:undefined
  const queue=Object.entries(d.queue).filter(([,p])=>p.report.person===person)
  const offline=field&&reply===1
  const tasks=(offline?d.snapshot:d.tasks).filter(t=>t.person===person&&t.date===date)
  const existing=pending?.report??d.reports[key]
  const r:Report=edits[key]??existing??{person,date,shift,hours:'',lines:[],status:'Черновик',version:0}
  const readonly=Boolean(pending)||r.status==='Принят'&&!edits[key]
  const guided=page==='c'
  const split=page==='a'&&!field
  const inline=page==='b'&&screen==='tasks'
  const ok=r.lines.length>0&&r.lines.every(l=>valid(l)&&(!l.amount||number(l.amount)>0))&&number(r.hours)>0&&number(r.hours)<=24
  const edited=(l:Line)=>!!l.task&&tasks.some(t=>t.id===l.task&&(t.kind!==l.kind||label(t).trim()!==label(l).trim()))
  function navigate(next:string){
    setScreen(next);setMessage('');setFocus('');setReview(false);setConfirm(false)
    if(content.current) content.current.scrollTop=0
  }
  function change(report:Report){
    setEdits({...edits,[key]:report});setMessage('');setConfirm(false)
  }
  function add(task?:Task){
    const previous=task&&r.lines.find(l=>l.task===task.id)
    const line=previous??lineFor(task)
    if(!previous&&!readonly)change({...r,lines:[...r.lines,line]})
    navigate((inline&&task||guided&&task&&!previous)?'tasks':'edit')
    setFocus(line.id)
    if(previous)setMessage('Открыта существующая строка. Дубликат не создан.')
    if(!guided||previous)requestAnimationFrame(()=>content.current?.querySelector('#line-'+line.id)?.scrollIntoView({block:'nearest'}))
  }
  function forget(k:string){
    const next={...edits};delete next[k];setEdits(next)
  }
  function save(submit:boolean){
    const value:Report={...r,lines:r.lines.map(l=>edited(l)?{...l,task:undefined}:l),
      status:submit||r.status==='Принят'?'На приёмке':r.status,reason:submit?undefined:r.reason,
      revision:r.status==='Принят'||r.revision}
    if(r.status==='Принят'&&existing&&number(r.hours)===number(existing.hours)&&JSON.stringify(value.lines)===JSON.stringify(existing.lines)){
      forget(key);setMessage('Изменений нет. Отчёт остаётся принятым.');return
    }
    if(field&&reply!==0){
      const failure=reply===1?undefined:failureText(reply)
      update({...d,queue:{...d.queue,[key]:{report:value,op:newLocalId(),failure}}})
      forget(key);navigate('sync');return
    }
    if((d.reports[key]?.version??0)!==r.version){
      setMessage('Версия отчёта изменилась. Ввод сохранён, проверьте актуальную версию.');return
    }
    update({...d,reports:{...d.reports,[key]:{...value,version:r.version+1}},snapshot:field?d.tasks:d.snapshot})
    forget(key);navigate('edit');setMessage(value.status==='На приёмке'?'Отчёт подан на приёмку.':value.status==='Возвращён'?'Изменения сохранены. Отчёт ждёт повторной подачи.':'Черновик сохранён.')
  }
  function failureText(code:number){
    return code===2?'Сервер пока не поддерживает внепроектные отчёты. Повторите после обновления.':'Период компании закрыт. Обратитесь к руководителю.'
  }
  function sync(k:string){
    const item=d.queue[k]
    const failure=reply>1?failureText(reply):(d.reports[k]?.version??0)!==item.report.version?'Версия отчёта изменилась. Сверьте данные с вебом.':''
    const next={...d.queue}
    if(failure){
      next[k]={...item,failure}
      update({...d,snapshot:d.tasks,queue:next});return
    }
    delete next[k]
    update({...d,snapshot:d.tasks,queue:next,reports:{...d.reports,[k]:{...item.report,version:item.report.version+1}}})
    setDate(item.report.date);setShift(item.report.shift);forget(k);navigate('edit')
    setMessage('Доставлено. '+(item.report.lines.some(l=>d.tasks.some(t=>t.id===l.task&&t.cancelled))?'Подтверждение получено до отмены. Допуск действует, период открыт.':''))
  }
  const context=<div className="w63-stack">
    <div className="w63-row"><h2 className="text-title-large">{screen==='tasks'?'Мои задания':screen==='reports'?'Отчёты':'Внепроектный отчёт'}</h2>
      <span className="w63-muted">{people[person]}</span></div>
    <div className="w63-fields"><DateField label="Начало смены" value={date} onChange={v=>{if(v){setDate(v);navigate('tasks')}}}/>
      <Pick title="Смена" items={shifts} value={shift} onPick={v=>{setShift(v);navigate('tasks')}}/></div>
    <p className="w63-muted">Вне проекта · Владивосток {shift===1?'· Ночная смена относится к дате начала':''}</p>
    {offline&&<p className="text-label-large text-primary">Без сети · Данные с устройства</p>}
    {guided&&screen!=='reports'&&<div className="w65-steps">{['1 Работы','2 Факт','3 Проверка'].map((s,i)=><span key={s} aria-current={i===(review?2:screen==='tasks'?0:1)?'step':undefined}>{s}</span>)}</div>}
    {message&&<Banner tone="info">{message}</Banner>}
    {r.reason&&<Banner tone="info">Возвращён · {r.reason}</Banner>}
    {pending&&<Banner tone="info">Сохранено на устройстве. Доставка в разделе «Связь».</Banner>}
  </div>
  function lineEditor(l:Line){
    const task=tasks.find(t=>t.id===l.task)
    function patch(changes:Partial<Line>){change({...r,lines:r.lines.map(item=>item===l?{...l,...changes}:item)})}
    return <div key={l.id} id={'line-'+l.id} className={'w63-stack w65-line '+(focus===l.id?'w65-active':'')}>
      <div className="w63-row"><strong>{task?task.id+' · '+label(task):'Своя работа'}</strong>
        <Button variant="text" onClick={()=>change({...r,lines:r.lines.filter(item=>item!==l)})}>Удалить</Button></div>
      {task?.cancelled&&<p className="text-error">Задание отменено · записанный факт сохранён</p>}
      <WorkFields work={l} change={w=>patch({...w,amount:w.kind===l.kind?l.amount:''})}/>
      {edited(l)&&<Banner tone="info">После сохранения работа станет самостоятельной и перестанет подтверждать задание.</Banner>}
      {l.kind!==3&&<TextField label={'Объём, '+units[l.kind]+' (необязательно)'} type="number" step="any" min="0.001" value={l.amount} onChange={e=>patch({amount:e.target.value})}/>}
    </div>
  }
  const list=<div className="w63-stack">
    {tasks.map(t=>{
      const l=r.lines.find(item=>item.task===t.id)
      return <Card key={t.id} title={label(t)} variant={l?'filled':'outlined'}>
        <div className="w63-stack">
          <p className="w63-muted">{t.id} · {managers[t.owner]} {units[t.kind]&&'· '+units[t.kind]}</p>
          {t.cancelled?<p className="text-error">Отменено · перенос недоступен</p>:
            (!readonly||l)&&<div className="w63-actions"><Button variant={l?'tonal':'outlined'} onClick={()=>add(t)}>
              {l?'Открыть строку':guided?'Выбрать работу':'Перенести в отчёт'}</Button></div>}
          {inline&&l&&!readonly&&lineEditor(l)}
        </div>
      </Card>
    })}
    {!tasks.length&&<p>На эту дату нет заданий. Можно внести свою работу.</p>}
    {!readonly&&(!inline||!r.lines.length)&&<Button variant="outlined" onClick={()=>add()}>Добавить свою работу</Button>}
    {guided&&!!r.lines.length&&<Button onClick={()=>navigate('edit')}>Далее · выбрано {r.lines.length}</Button>}
    {!guided&&!split&&!inline&&!!r.lines.length&&<Button onClick={()=>navigate('edit')}>Открыть отчёт</Button>}
  </div>
  const editor=<div className="w63-stack">
    <div className="w63-row"><h3 className="text-title-medium">Вне проекта · строк {r.lines.length}</h3><span className="text-label-large text-primary">{r.status}</span></div>
    {!r.lines.length?<p className="w63-muted">Перенесите задание или добавьте свою работу. Часы указываются на весь отчёт.</p>:
      readonly||review?<Facts r={r} tasks={tasks}/>:<>
        {r.lines.filter(l=>!inline||!l.task).map(lineEditor)}
        <div className="w63-actions"><Button variant="outlined" onClick={()=>add()}>Добавить свою работу</Button></div>
        <TextField label="Часы вне проекта" type="number" step="any" min="0.01" max="24" value={r.hours} onChange={e=>change({...r,hours:e.target.value})}/>
        <p className="w63-muted">Одно значение на все работы этой смены, до 24 ч.</p>
      </>}
    {r.status==='Принят'&&!pending&&(readonly?<Button variant="outlined" onClick={()=>setConfirm(true)}>Исправить отчёт</Button>:<Banner tone="info">После сохранения нужна повторная приёмка.</Banner>)}
    {confirm&&<><Banner tone="info">Изменения вернут отчёт на приёмку. Часы и выполнение будут пересчитаны.</Banner>
      <Button onClick={()=>change({...r})}>Продолжить правку</Button></>}
    {!readonly&&!!r.lines.length&&<div className="w63-actions">
      {guided&&!review?<Button disabled={!ok} onClick={()=>{setReview(true);if(content.current)content.current.scrollTop=0}}>Проверить отчёт</Button>:
        <Button disabled={!ok} onClick={()=>save(true)}>{r.status==='На приёмке'?'Сохранить правку':offline?'Подать при появлении сети':'Подать на приёмку'}</Button>}
      {r.status!=='Принят'&&r.status!=='На приёмке'&&<Button variant="outlined" disabled={!ok} onClick={()=>save(false)}>{offline?'Сохранить на устройстве':r.status==='Возвращён'?'Сохранить правку':'Сохранить черновик'}</Button>}
      {review&&<Button variant="text" onClick={()=>setReview(false)}>Исправить</Button>}
    </div>}
    {!inline&&!split&&<Button variant="text" onClick={()=>navigate('tasks')}>К заданиям</Button>}
  </div>
  const syncPanel=<div className="w63-stack">
    <h2 className="text-title-large">Связь · {queue.length} в очереди</h2>
    {!queue.length&&<p>Все изменения переданы.</p>}
    {queue.map(([k,item])=><Card key={k} title={reportTitle(item.report)} variant="outlined"><div className="w63-stack">
      <p className="w63-muted">Сохранено на устройстве · {item.op.slice(0,8)}</p>
      {item.failure&&<Banner tone="error">Отказ доставки. {item.failure} Ввод и операция сохранены.</Banner>}
      <Facts r={item.report} tasks={offline?d.snapshot:d.tasks}/>
      {item.report.lines.some(l=>d.tasks.some(t=>t.id===l.task&&t.cancelled))&&!offline&&<p>Подтверждение выдано до отмены. При действующем допуске и открытом периоде факт можно доставить.</p>}
      <Button disabled={offline} onClick={()=>sync(k)}>{item.failure?'Повторить доставку':'Доставить'}</Button>
      <Button variant="text" onClick={()=>{setDate(item.report.date);setShift(item.report.shift);navigate('edit')}}>Открыть ввод</Button>
    </div></Card>)}
    {offline&&<p>Для доставки включите сеть в настройках макета.</p>}
  </div>
  const nav=<nav className="w63-nav" aria-label="Разделы монтажника">
    {['reports','tasks','sync','profile'].slice(0,field?4:2).map((id,i)=><Button key={id}
      variant={screen===id||screen==='edit'&&i===0?'tonal':'text'} onClick={()=>navigate(id)}>
      <Icon icon={[List,DateRange,Info,Person][i]} size={20}/><span>{['Отчёты',field?'Задания':'Мои задания','Связь'+(queue.length?' · '+queue.length:''),'Профиль'][i]}</span>
    </Button>)}
  </nav>
  return <section className={'w63-app '+(field?'w63-field':'w63-web')} style={field?fieldTheme(theme):undefined} aria-label={field?'BHS.CRG Field':'Монтажник · веб'}>
    <header className="w63-appbar"><span>{field?'BHS.CRG Field':'Учёт работ'}</span><span className="w63-muted">{field?offline?'Без сети':'В сети':'Монтажник'}</span></header>
    {!field&&nav}
    <div className="w63-content w63-stack" ref={content}>
      {screen==='sync'?syncPanel:screen==='profile'?<><h2 className="text-title-large">{people[person]}</h2><p>Монтажник · Владивосток</p></>:<>
        {context}
        {screen==='reports'?<>
          {person===0&&date===today&&shift===0&&<Card title="ЖК «Маяк»" variant="outlined">По стройке · 6 ч · Принят</Card>}
          <Card title="Вне проекта" variant="outlined"><div className="w63-stack">
            <p>{r.lines.length?r.status+' · '+(r.hours||'—')+' ч':'Нет отчёта за смену'}</p>
            <Button onClick={()=>r.lines.length?navigate('edit'):add()}>{r.lines.length?'Открыть отчёт':'Создать внепроектный отчёт'}</Button>
          </div></Card>
        </>:split?<div className="w63-split">{list}{editor}</div>:screen==='tasks'?<>{list}{inline&&!!r.lines.length&&editor}</>:editor}
      </>}
    </div>
    {field&&nav}
  </section>
}
