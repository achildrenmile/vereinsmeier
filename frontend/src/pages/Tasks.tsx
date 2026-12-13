import { useState } from 'react'
import { api } from '../api'
import { Card, ErrorBox, Field, useLoad } from '../ui'
import type { MyTask, Task } from '../tasks/model'
import { TaskQuestions } from '../tasks/Panels'
import TaskForm from '../tasks/TaskForm'
import { MyTaskItem, TaskItem } from '../tasks/TaskItem'

/** Tasks from resolutions and meetings (UC-B-05): all for the Präsidium, the own ones for everybody else. */
export default function Tasks({ praesidium }: { praesidium: boolean }) {
  return praesidium ? <AllTasks /> : <MyTasks />
}

const views: Record<string, [string, (t: Task) => boolean]> = {
  open: ['Offen', t => t.status === 'Open'],
  overdue: ['Überfällig', t => t.overdue],
  reassign: ['Neu zuweisen', t => t.reassign != null],
  mine: ['Meine', t => t.mine && t.status === 'Open'],
  closed: ['Erledigt und entfallen', t => t.status !== 'Open'],
}

function AllTasks() {
  const [list, error, reload] = useLoad(() => api.get<Task[]>('/api/tasks'))
  const [view, setView] = useState('open')
  const [creating, setCreating] = useState(false)
  const shown = (list ?? []).filter(views[view][1])
  return (
    <>
      <TaskQuestions onAnswered={reload} />
      <Card title="Aufgaben" actions={!creating && <button onClick={() => setCreating(true)}>Neue Aufgabe</button>}>
        {creating && <TaskForm onSaved={() => { setCreating(false); reload() }} onCancel={() => setCreating(false)} />}
        <Field label="Anzeigen"><select value={view} onChange={e => setView(e.target.value)}>
          {Object.entries(views).map(([key, [label, matches]]) => <option key={key} value={key}>{label} ({(list ?? []).filter(matches).length})</option>)}</select></Field>
        <ErrorBox error={error} />
        {list && shown.length === 0 && <p className="muted">Keine Aufgaben in dieser Ansicht.</p>}
        <ul className="plain">{shown.map(t => <TaskItem key={`${t.id}-${t.revision}`} t={t} onChanged={reload} />)}</ul>
      </Card>
    </>
  )
}

function MyTasks() {
  const [list, error, reload] = useLoad(() => api.get<MyTask[]>('/api/me/tasks'))
  const open = (list ?? []).filter(t => t.status === 'Open')
  const closed = (list ?? []).filter(t => t.status !== 'Open')
  return (
    <>
      <Card title="Meine Aufgaben">
        <ErrorBox error={error} />
        {list && open.length === 0 && <p className="muted">Du hast keine offenen Aufgaben.</p>}
        <ul className="plain">{open.map(t => <MyTaskItem key={`${t.id}-${t.revision}`} t={t} onChanged={reload} />)}</ul>
        <p className="muted">Fällt eine Aufgabe weg oder kannst du sie nicht übernehmen, wende dich bitte an das Präsidium.</p>
      </Card>
      {closed.length > 0 && <Card title="Abgeschlossen">
        <ul className="plain">{closed.map(t => <MyTaskItem key={t.id} t={t} onChanged={reload} />)}</ul>
      </Card>}
    </>
  )
}
