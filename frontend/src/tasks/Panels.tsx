import { useState } from 'react'
import { Link } from 'react-router-dom'
import { api } from '../api'
import { isPraesidium } from '../auth'
import { Card, ErrorBox, useAction, useLoad } from '../ui'
import '../governance/governance.css'
import './tasks.css'
import type { AgendaSuggestion, MyTask, Question, Task } from './model'
import TaskForm from './TaskForm'
import { TaskItem } from './TaskItem'

/** Asks once per adopted resolution whether a task follows. Shows nothing without an open question. */
export function TaskQuestions({ version = 0, meetingId, onAnswered }: { version?: number; meetingId?: string; onAnswered?: () => void }) {
  const [list, error, reload] = useLoad(() => api.get<Question[]>('/api/tasks/questions'), [version])
  const [creating, setCreating] = useState<string | null>(null)
  const answered = () => { setCreating(null); reload(); onAnswered?.() }
  const [run, actionError, busy] = useAction(answered)
  const questions = (list ?? []).filter(q => !meetingId || q.meetingId === meetingId)
  if (questions.length === 0) return <ErrorBox error={error} />
  return (
    <Card title="Folgt daraus eine Aufgabe?">
      <ul className="plain">{questions.map(q => (
        <li key={q.resolutionId} className="task">
          <div>Beschluss {q.label} <strong>{q.title}</strong></div>
          {creating === q.resolutionId
            ? <TaskForm origin={{ resolutionId: q.resolutionId }} onSaved={answered} onCancel={() => setCreating(null)} />
            : <div className="row">
              <button onClick={() => setCreating(q.resolutionId)}>Aufgabe anlegen</button>
              <button className="secondary" disabled={busy} onClick={() => run(() => api.post(`/api/tasks/questions/${q.resolutionId}/no-task`))}>Keine Aufgabe</button>
            </div>}
        </li>))}</ul>
      <ErrorBox error={actionError ?? error} />
    </Card>
  )
}

/** The tasks of a resolution in the register. They never change the resolution. */
export function ResolutionTasks({ resolutionId, adopted }: { resolutionId: string; adopted: boolean }) {
  const [list, error, reload] = useLoad(() => (adopted ? api.get<Task[]>(`/api/tasks?resolutionId=${resolutionId}`) : Promise.resolve([])), [resolutionId, adopted])
  const [creating, setCreating] = useState(false)
  if (!adopted) return null
  return (
    <>
      <h3>Aufgaben</h3>
      <ErrorBox error={error} />
      {list?.length === 0 && !creating && <p className="muted">Keine Aufgaben zu diesem Beschluss.</p>}
      <ul className="plain">{(list ?? []).map(t => <TaskItem key={`${t.id}-${t.revision}`} t={t} showResolution={false} onChanged={reload} />)}</ul>
      {creating ? <TaskForm origin={{ resolutionId }} onSaved={() => { setCreating(false); reload() }} onCancel={() => setCreating(false)} />
        : <button className="secondary" onClick={() => setCreating(true)}>Aufgabe anlegen</button>}
    </>
  )
}

/** Tasks from the agenda and the resolutions of a meeting, with the questions for its new resolutions. */
export function MeetingTasks({ meetingId, agenda, version }: { meetingId: string; agenda: string[]; version: number }) {
  const [list, error, reload] = useLoad(() => api.get<Task[]>(`/api/tasks?meetingId=${meetingId}`), [meetingId, version])
  const [creating, setCreating] = useState(false)
  return (
    <>
      <h3>Aufgaben aus dieser Sitzung</h3>
      <TaskQuestions version={version} meetingId={meetingId} onAnswered={reload} />
      <ErrorBox error={error} />
      {list?.length === 0 && !creating && <p className="muted">Noch keine.</p>}
      <ul className="plain">{(list ?? []).map(t => <TaskItem key={`${t.id}-${t.revision}`} t={t} onChanged={reload} />)}</ul>
      {creating ? <TaskForm origin={{ meetingId, agenda }} onSaved={() => { setCreating(false); reload() }} onCancel={() => setCreating(false)} />
        : agenda.length > 0 && <button className="secondary" onClick={() => setCreating(true)}>Aufgabe aus der Tagesordnung</button>}
    </>
  )
}

/** Open tasks to put on the agenda of a new Präsidium meeting. */
export function TaskAgendaSuggestions({ agenda, onAdd }: { agenda: string; onAdd: (lines: string[]) => void }) {
  const [list, error] = useLoad(() => api.get<AgendaSuggestion[]>('/api/tasks/agenda-suggestions'))
  const lines = agenda.split('\n').map(l => l.trim())
  const open = (list ?? []).filter(s => !lines.includes(s.text))
  const overdue = open.filter(s => s.overdue)
  if (open.length === 0) return <ErrorBox error={error} />
  return (
    <div className="panel">
      <h3>Vorschläge aus offenen Aufgaben</h3>
      <ul className="plain">{open.map(s => (
        <li key={s.taskId} className="choice"><div>{s.text}</div><button type="button" className="secondary" onClick={() => onAdd([s.text])}>Übernehmen</button></li>))}</ul>
      {overdue.length > 1 && <button type="button" className="link" onClick={() => onAdd(overdue.map(s => s.text))}>Alle überfälligen übernehmen</button>}
    </div>
  )
}

/** Dashboard: all open tasks for the Präsidium; for others the own ones, if there are any. */
export function TaskTile({ roles }: { roles: string[] }) {
  const all = isPraesidium(roles)
  const [list] = useLoad(() => (all ? api.get<Task[]>('/api/tasks?closed=false') : api.get<MyTask[]>('/api/me/tasks')), [all])
  const open: (MyTask | Task)[] = (list ?? []).filter(t => t.status === 'Open')
  if (open.length === 0 && !all) return null
  const overdue = open.filter(t => t.overdue)
  const reassign = open.filter(t => 'reassign' in t && t.reassign).length
  return (
    <Card title={all ? 'Offene Aufgaben' : 'Meine offenen Aufgaben'}>
      <p className="big">{list ? open.length : '–'}</p>
      {overdue.length > 0 && <div className="error">{overdue.length} überfällig: {overdue.slice(0, 3).map(t => t.title).join(', ')}{overdue.length > 3 && ' …'}</div>}
      {reassign > 0 && <p className="warning">{reassign} neu zuweisen</p>}
      <Link className="tap" to="/aufgaben">Zu den Aufgaben</Link>
    </Card>
  )
}
