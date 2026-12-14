import { newLocalId } from '@/shared/utils/localId'

export const people = ['Иван Соколов', 'Анна Орлова']
export const managers = ['Мария Власова', 'Олег Лебедев']
export const today = '2026-12-13'
export const shifts = ['Дневная', 'Ночная']
export const works = ['Комплектация наборов', 'Проверка инструмента', 'Нарезка кабеля', 'Свободное описание']
export const units = ['компл.', 'шт.', 'м', '']
export const roles = ['Выдача', 'Мои задания', 'Field', 'Приёмка', 'Сводка']
export const variants = [
  ['a', 'Список и отчёт', 'Выберите задание в списке. Справа откроется весь отчёт смены. В Field список и отчёт занимают отдельные экраны.'],
  ['b', 'Работа в карточке', 'Вносите факт прямо под заданием. Общие часы и подача доступны в одной карточке смены. В Field не нужно покидать задания.'],
  ['c', 'По шагам', 'Сначала выберите работы, затем укажите объёмы и часы. Отдельный шаг перед подачей покажет весь отчёт.'],
]
export type Work = { kind:number, note:string }
export type Task = Work & { id:string, owner:number, person:number, date:string, cancelled:boolean }
export type Line = Work & { id:string, task?:string, amount:string }
export type Report = { person:number, date:string, shift:number, lines:Line[], hours:string,
  status:'Черновик'|'На приёмке'|'Возвращён'|'Принят', reason?:string, version:number, revision?:boolean }
export type Pending = { report:Report, op:string, failure?:string }
export type Demo = { tasks:Task[], snapshot:Task[], reports:Record<string,Report>, queue:Record<string,Pending> }
export const keyFor = (r:Pick<Report,'person'|'date'|'shift'>) => [r.person,r.date,r.shift].join('/')
export const label = (w:Work) => w.kind === 3 ? w.note : works[w.kind]
export const dateLabel = (date:string) => date.split('-').reverse().join('.')
export const number = (v:string) => Number(v.replace(',','.'))
export const valid = (w:Work) => Boolean(label(w).trim())
export const lineFor = (task?:Task):Line => ({id:newLocalId(),kind:task?.kind??3,note:task?.note??'',amount:'',task:task?.id})
export function initial(mode='empty'):Demo {
  const tasks:Task[] = [
    {id:'ВП-41',owner:0,person:0,date:today,kind:0,note:'',cancelled:false},
    {id:'ВП-42',owner:1,person:0,date:today,kind:3,note:'Разобрать возвраты со склада',cancelled:false},
  ]
  const report:Report = {person:0,date:today,shift:0,hours:'2',version:1,
    lines:[{...lineFor(tasks[0]),amount:'4'},lineFor(tasks[1]),{...lineFor(),note:'Подготовить стеллажи'}],
    status:mode==='accepted'?'Принят':'На приёмке'}
  return {tasks,snapshot:tasks,reports:mode==='empty'?{}:{[keyFor(report)]:report},queue:{}}
}


export const replies=['В сети','Без сети','Отказ · нет поддержки обмена','Отказ · период закрыт']
export const reportTitle = (r:Report) => people[r.person]+' · '+dateLabel(r.date)+' · '+shifts[r.shift]
