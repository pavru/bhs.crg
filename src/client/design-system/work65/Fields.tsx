import { Button } from '@/shared/ui/Button'
import { Select, SelectItem } from '@/shared/ui/Select'
import { TextField } from '@/shared/ui/TextField'
import { works, units, type Work, type Report, label, type Task } from './model'

export function Pick({title,items,value,onPick}:{title:string,items:string[],value:number,onPick:(i:number)=>void}) {
  return <Select label={title} value={String(value)} onValueChange={v=>onPick(Number(v))}>
    {items.map((item,i)=><SelectItem key={i} value={String(i)}>{item}</SelectItem>)}
  </Select>
}
export function WorkFields({work,change}:{work:Work,change:(w:Work)=>void}) {
  return <div className="w63-stack">
    <div className="w63-actions">{['Справочник','Описание'].map((s,i)=>
      <Button key={i} variant={(work.kind===3)===(i===1)?'tonal':'outlined'} aria-pressed={(work.kind===3)===(i===1)}
        onClick={()=>change({...work,kind:i?3:0})}>{s}</Button>)}</div>
    {work.kind===3?<TextField label="Описание работы" value={work.note} onChange={e=>change({...work,note:e.target.value})}/>:
      <Pick title="Вид работы" value={work.kind} items={works.slice(0,3).map((w,i)=>w+' · '+units[i])} onPick={kind=>change({...work,kind})}/>}
  </div>
}
export function Facts({r,tasks}:{r:Report,tasks:Task[]}) {
  return <div className="w63-stack">
    {r.lines.map(l=><div key={l.id} className="w63-row"><div>
      <p className="text-title-small">{label(l)}</p>
      <p className="w63-muted">{l.task??'Самостоятельно'} {tasks.find(t=>t.id===l.task)?.cancelled&&<strong className="text-error"> · Задание отменено</strong>}</p>
    </div>{l.kind!==3&&<span>{l.amount?l.amount+' '+units[l.kind]:'Без объёма'}</span>}</div>)}
    <div className="w63-row text-title-medium">Всего вне проекта <strong>{r.hours} ч</strong></div>
  </div>
}
