import { useState } from 'react'
import { Button } from '@/shared/ui/Button'
import { Card } from '@/shared/ui/Card'
import { DateField } from '@/shared/ui/DateField'
import { TextField } from '@/shared/ui/TextField'
import { Banner } from '@/shared/ui/Banner'
import { ConfirmDialog } from '@/shared/ui/ConfirmDialog'
import { Facts, Pick, WorkFields } from './Fields'
import { dateLabel, keyFor, label, managers, number, people, shifts, reportTitle, today, units, valid, type Demo, type Task, type Report } from './model'

type Props = {d:Demo, update:(d:Demo)=>void, page:string}
export function Manager({d,update,page}:Props) {
  const [owner,setOwner]=useState(0)
  const [form,setForm]=useState<Task>()
  const [check,setCheck]=useState(false)
  const [cancel,setCancel]=useState<Task>()
  const [notice,setNotice]=useState('')
  const [selected,select]=useState('')
  const rows=d.tasks.filter(t=>t.owner===owner)
  const current=rows.find(t=>t.id===selected)??rows[0]
  function start(t?:Task){
    setCheck(false);setNotice('')
    setForm(t??{owner,id:'',kind:1,note:'',person:0,date:today,cancelled:false})
  }
  function save() {
    if(!form)return
    const id='ВП-'+(41+d.tasks.length)
    update({...d,tasks:[{...form,id},...d.tasks.map(t=>t.id===form.id?{...t,cancelled:true}:t)]})
    setNotice('Задание '+id+' выдано · '+people[form.person]+' · '+dateLabel(form.date))
    select(id);setForm(undefined)
  }
  const editor=form&&<Card title={check?'Проверка задания':form.id?'Заменить задание':'Новое задание'} variant="filled">
    <div className="w63-stack">
      {page==='c'&&<p className="text-label-large text-primary">{check?'2 из 2 · Выдача':'1 из 2 · Сотрудник и работа'}</p>}
      {form.id&&<Banner tone="info">Прежнее задание будет отменено. Записанный факт останется за ним.</Banner>}
      {check?<><p>{people[form.person]} · {dateLabel(form.date)}</p><p>{label(form)} {units[form.kind]}</p></>:<>
        <Pick title="Монтажник" value={form.person} items={people} onPick={person=>setForm({...form,person})}/>
        <DateField label="Дата задания" value={form.date} onChange={date=>setForm({...form,date})}/>
        <WorkFields work={form} change={w=>setForm({...form,...w})}/>
      </>}
      <div className="w63-actions">
        <Button disabled={!form.date||!valid(form)} onClick={()=>page==='c'&&!check?setCheck(true):save()}>{page==='c'&&!check?'Проверить':'Выдать задание'}</Button>
        <Button variant="text" onClick={()=>check?setCheck(false):setForm(undefined)}>{check?'Назад':'Закрыть'}</Button>
      </div>
    </div>
  </Card>
  function card(t:Task){
    const hits=Object.values(d.reports).filter(r=>r.status==='Принят').flatMap(r=>r.lines.filter(l=>l.task===t.id))
    return <Card key={t.id} title={label(t)} variant="outlined"><div className="w63-stack">
      <p className="w63-muted">{t.id} · {people[t.person]} · {dateLabel(t.date)}</p>
      <p>{t.cancelled?'Отменено':'Выдано'} · {hits.length?'Выполнено · '+hits.map(l=>l.amount?l.amount+' '+units[l.kind]:'без объёма').join(', '):'Нет принятого факта'}</p>
      {!t.cancelled&&<div className="w63-actions"><Button variant="outlined" onClick={()=>start(t)}>Изменить</Button>
        <Button variant="text" onClick={()=>setCancel(t)}>Отменить задание</Button></div>}
    </div></Card>
  }
  return <div className="w63-stack">
    <div className="w63-row"><h2 className="text-headline-small">Внепроектные задания</h2>
      {!form&&<Button onClick={()=>start()}>Выдать задание</Button>}</div>
    <div className="w63-fields"><Pick title="Выдавший менеджер" items={managers} value={owner} onPick={i=>{setOwner(i);setForm(undefined);setNotice('')}}/>
      <p className="w63-muted">Только свои задания и их результат. Приёмка доступна руководителю.</p></div>
    {notice&&<Banner tone="info">{notice}</Banner>}
    {page==='a'?<div className="w63-split"><div className="w63-list">{rows.map(t=><Button key={t.id} variant={current===t&&!form?'tonal':'text'} onClick={()=>{select(t.id);setForm(undefined)}}>{t.id} · {label(t)}</Button>)}</div>
      {editor??card(current)}</div>:<>{editor}{(!form||page==='b')&&<div className="w63-cards">{rows.map(card)}</div>}</>}
    <ConfirmDialog open={!!cancel} onOpenChange={v=>{if(!v)setCancel(undefined)}} title="Отменить задание?" description="Новый перенос станет недоступен. Ранее записанный факт можно будет передать с действующим подтверждением."
      confirmLabel="Отменить задание" onConfirm={()=>{update({...d,tasks:d.tasks.map(t=>t===cancel?{...t,cancelled:true}:t)});setCancel(undefined);setNotice('Задание отменено.')}}/>
  </div>
}

export function Review({d,update,page}:Props){
  const [selection,choose]=useState('')
  const [reason,setReason]=useState('')
  const [back,setBack]=useState(false)
  const [notice,setNotice]=useState('')
  const rows=Object.values(d.reports).filter(r=>r.status==='На приёмке')
  const r=rows.find(r=>keyFor(r)===selection)??(page!=='c'?rows[0]:undefined)
  function decide(report:Report,status:Report['status']){
    update({...d,reports:{...d.reports,[keyFor(report)]:{...report,status,version:report.version+1,reason:back?reason:undefined}}})
    setNotice(status==='Принят'?'Отчёт принят. Часы учтены в сводке.':'Отчёт возвращён монтажнику с комментарием.')
    setBack(false);setReason('');choose('')
  }
  const detail=r&&<Card title={reportTitle(r)} variant="outlined">
    <div className="w63-stack">{r.revision&&<Banner tone="info">Изменение принятого</Banner>}<Facts r={r} tasks={d.tasks}/>
      {back&&<TextField label="Причина возврата" value={reason} onChange={e=>setReason(e.target.value)}/>}
      <div className="w63-actions">
        <Button disabled={back&&!reason.trim()} onClick={()=>decide(r,back?'Возвращён':'Принят')}>{back?'Вернуть монтажнику':'Принять отчёт'}</Button>
        <Button variant="outlined" onClick={()=>setBack(!back)}>{back?'Назад':'Вернуть'}</Button>
        {page==='c'&&<Button variant="text" onClick={()=>choose('')}>К очереди</Button>}
      </div>
    </div>
  </Card>
  return <div className="w63-stack"><h2 className="text-headline-small">Приёмка внепроектных отчётов</h2>
    <p className="w63-muted">Руководитель · право приёмки внепроектных отчётов</p>
    {notice&&<Banner tone="info">{notice}</Banner>}
    {!rows.length?<p>Нет отчётов на приёмке. Подайте отчёт от монтажника или загрузите пример «На приёмке».</p>:
      <div className={page==='a'?'w63-split':'w63-stack'}>
        {!(page==='c'&&r)&&<div className="w63-list">{rows.map(item=><div key={keyFor(item)} className="w63-stack">
          {(page!=='b'||item!==r)&&<Button variant={r===item?'tonal':'outlined'} onClick={()=>{choose(keyFor(item));setBack(false);setReason('')}}>{reportTitle(item)}</Button>}
          {page==='b'&&item===r&&detail}</div>)}</div>}
        {page!=='b'&&detail}
      </div>}
  </div>
}

export function Summary({d}:{d:Demo}){
  const [person,pick]=useState(0)
  const [date,change]=useState(today)
  const site=person===0&&date===today?6:0
  const reports=Object.values(d.reports).filter(r=>r.person===person&&r.date===date&&r.status==='Принят')
  const hours=reports.reduce((sum,r)=>sum+number(r.hours),0)
  return <div className="w63-stack"><h2 className="text-headline-small">Принятые часы</h2>
    <p className="w63-muted">Руководитель · чтение всех отчётов</p>
    <div className="w63-fields"><Pick title="Сотрудник" items={people} value={person} onPick={pick}/><DateField label="Дата" value={date} onChange={change}/></div>
    <div className="w63-cards">{['ЖК «Маяк»','Вне проекта','Итого за день'].map((name,i)=><Card key={i} title={name} variant={i===2?'filled':'outlined'}><strong className="text-headline-medium">{[site,hours,site+hours][i]} ч</strong></Card>)}</div>
    {reports.map(r=><div key={keyFor(r)} className="w63-row"><span>Вне проекта · {shifts[r.shift]} смена</span><strong>{r.hours} ч</strong></div>)}
    {!reports.length&&<p>Принятых внепроектных отчётов за эту дату пока нет.</p>}
  </div>
}
