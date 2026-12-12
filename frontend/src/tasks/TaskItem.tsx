import { useState } from 'react'
import { api, date } from '../api'
import { Badge, ErrorBox, Field, useAction } from '../ui'
import { statusText, type MyTask, type Task } from './model'
import TaskForm from './TaskForm'

type Action = 'edit' | 'done' | 'drop'

const State = ({ t }: { t: MyTask }) => t.status === 'Open'
  ? t.overdue ? <Badge tone="bad">überfällig</Badge> : <Badge>offen</Badge>
  : <Badge tone={t.status === 'Done' ? 'ok' : 'neutral'}>{statusText(t.status)}</Badge>

/** One task for the Präsidium, with everything that can be done with it. */
export function TaskItem({ t, showResolution = true, onChanged }: { t: Task; showResolution?: boolean; onChanged: () => void }) {
  const [action, setAction] = useState<Action | null>(null)
  const done = () => { setAction(null); onChanged() }
  const open = t.status === 'Open'
  return (
    <li className="task">
      <div className="badges"><State t={t} />{t.reassign && <Badge tone="warn">neu zuweisen</Badge>}{t.mine && open && <Badge>meine</Badge>}</div>
      <strong>{t.title}</strong>
      <div>{t.responsible ?? 'niemand'}, fällig am {date(t.dueOn)}</div>
      {t.reassign && <p className="warning">{t.reassign} Bitte weise die Aufgabe neu zu.</p>}
      {showResolution && t.resolution && <div className="muted">Beschluss {t.resolution} {t.resolutionTitle}</div>}
      {t.agendaItem && <div className="muted">Sitzung{t.meetingStartsAt && ` vom ${date(t.meetingStartsAt)}`}: {t.agendaItem}</div>}
      {t.note && <p className="pre">{t.note}</p>}
      {!open && <p className="pre">{statusText(t.status)} am {date(t.closedOn)} von {t.closedBy}{t.closingText && `: ${t.closingText}`}</p>}
      {t.deletedFrom && <div className="muted">Wird ab {date(t.deletedFrom)} automatisch gelöscht.</div>}
      {action === null && <div className="row">
        {open && <button className="secondary" onClick={() => setAction('done')}>Erledigt</button>}
        {open && <button className="secondary" onClick={() => setAction('drop')}>Entfällt</button>}
        <button className="link" onClick={() => setAction('edit')}>{open ? 'Ändern' : 'Texte berichtigen'}</button>
      </div>}
      {action === 'edit' && <TaskForm task={t} onSaved={done} onCancel={() => setAction(null)} />}
      {(action === 'done' || action === 'drop') && <Closing t={t} drop={action === 'drop'} url={`/api/tasks/${t.id}/${action}`} onDone={done} onCancel={() => setAction(null)} />}
    </li>
  )
}

/** An own task: the responsible person can only mark it as done. */
export function MyTaskItem({ t, onChanged }: { t: MyTask; onChanged: () => void }) {
  const [closing, setClosing] = useState(false)
  return (
    <li className="task">
      <div className="badges"><State t={t} /></div>
      <strong>{t.title}</strong>
      <div>fällig am {date(t.dueOn)}</div>
      {t.resolution && <div className="muted">Beschluss {t.resolution}</div>}
      {t.agendaItem && <div className="muted">Tagesordnung: {t.agendaItem}</div>}
      {t.note && <p className="pre">{t.note}</p>}
      {t.status !== 'Open' && <p className="pre">{statusText(t.status)} am {date(t.closedOn)}{t.closingText && `: ${t.closingText}`}</p>}
      {t.status === 'Open' && !closing && <button className="secondary" onClick={() => setClosing(true)}>Erledigt</button>}
      {closing && <Closing t={t} drop={false} url={`/api/me/tasks/${t.id}/done`} onDone={() => { setClosing(false); onChanged() }} onCancel={() => setClosing(false)} />}
    </li>
  )
}

function Closing({ t, drop, url, onDone, onCancel }: { t: MyTask; drop: boolean; url: string; onDone: () => void; onCancel: () => void }) {
  const [text, setText] = useState('')
  const [run, error, busy] = useAction(onDone)
  return (
    <form className="panel" onSubmit={e => { e.preventDefault(); void run(() => api.post(url, { text: text || null, revision: t.revision })) }}>
      <Field label={drop ? 'Warum entfällt die Aufgabe?' : 'Ergebnis (optional)'}>
        <textarea rows={3} maxLength={2000} required={drop} value={text} onChange={e => setText(e.target.value)} /></Field>
      <p className="muted">Als Datum gilt heute. Danach kann die Aufgabe nicht wieder geöffnet werden.</p>
      <ErrorBox error={error} />
      <div className="row">
        <button disabled={busy}>{drop ? 'Aufgabe entfällt' : 'Als erledigt speichern'}</button>
        <button type="button" className="secondary" onClick={onCancel}>Abbrechen</button>
      </div>
    </form>
  )
}
