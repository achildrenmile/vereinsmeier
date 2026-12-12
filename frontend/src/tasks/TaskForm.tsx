import { useState } from 'react'
import { api, date, today } from '../api'
import { ErrorBox, Field, useAction, useLoad } from '../ui'
import type { People, Task } from './model'

type Origin = { resolutionId?: string; meetingId?: string; agenda?: string[] }

/** Creates a task, or changes an open one. Of a closed task only the texts can be corrected. */
export default function TaskForm({ task, origin, onSaved, onCancel }: { task?: Task; origin?: Origin; onSaved: () => void; onCancel: () => void }) {
  const closed = task != null && task.status !== 'Open'
  const [people] = useLoad(() => (closed ? Promise.resolve(null) : api.get<People>('/api/tasks/people')), [closed])
  const [f, setF] = useState({
    title: task?.title ?? '', note: task?.note ?? '', dueOn: task?.dueOn ?? '', responsibleId: task?.reassign ? '' : task?.responsibleId ?? '',
    agendaItem: '', closingText: task?.closingText ?? '',
  })
  const [run, error, busy] = useAction(onSaved)
  const needsAgenda = origin?.meetingId != null
  const save = () => run(() => (task
    ? api.put(`/api/tasks/${task.id}`, {
      title: f.title, note: f.note || null, dueOn: f.dueOn || null, responsibleId: closed ? null : f.responsibleId || null,
      closingText: closed ? f.closingText || null : null, revision: task.revision,
    })
    : api.post('/api/tasks', {
      title: f.title, note: f.note || null, dueOn: f.dueOn || null, responsibleId: f.responsibleId || null,
      resolutionId: origin?.resolutionId ?? null, meetingId: origin?.meetingId ?? null, agendaItem: needsAgenda ? f.agendaItem : null,
    })))

  return (
    <form className="panel" onSubmit={e => { e.preventDefault(); void save() }}>
      <h3>{task ? 'Aufgabe ändern' : 'Neue Aufgabe'}</h3>
      {needsAgenda && <Field label="Punkt der Tagesordnung"><select required value={f.agendaItem} onChange={e => setF({ ...f, agendaItem: e.target.value })}>
        <option value="">bitte wählen</option>{(origin.agenda ?? []).map((a, i) => <option key={i} value={a}>{a}</option>)}</select></Field>}
      <Field label="Was ist zu tun?"><input required maxLength={200} value={f.title} onChange={e => setF({ ...f, title: e.target.value })} /></Field>
      {!closed && <div className="grid2">
        <Field label="Verantwortlich"><select required={!task?.reassign} value={f.responsibleId} onChange={e => setF({ ...f, responsibleId: e.target.value })}>
          <option value="">bitte wählen</option>
          {(people?.people ?? []).map(p => <option key={p.id} value={p.id}>{p.name}{p.function && ` (${p.function})`}</option>)}</select></Field>
        <Field label="Fällig am"><input type="date" required min={task?.overdue ? task.dueOn : today()} value={f.dueOn} onChange={e => setF({ ...f, dueOn: e.target.value })} /></Field>
      </div>}
      <Field label="Notiz (optional)"><textarea rows={3} maxLength={2000} value={f.note} onChange={e => setF({ ...f, note: e.target.value })} /></Field>
      {closed && <Field label={task.status === 'Dropped' ? 'Grund' : 'Ergebnis (optional)'}><textarea rows={3} maxLength={2000} required={task.status === 'Dropped'} value={f.closingText} onChange={e => setF({ ...f, closingText: e.target.value })} /></Field>}
      {!closed && <p className="muted">
        {task ? 'Wird jemand anderer verantwortlich, bekommt diese Person ein E-Mail.' : 'Die Person bekommt ein E-Mail und wird 3 Tage vorher, am Tag der Fälligkeit und danach wöchentlich erinnert.'}
        {' '}Zur Auswahl stehen Mitglieder mit verknüpftem Zugang. Andere Personen kannst du in der Notiz nennen.
        {people != null && people.withoutLogin.length > 0 && ` Ohne Zugang im Präsidium: ${people.withoutLogin.join(', ')}.`}
      </p>}
      {task?.overdue && <p className="muted">Die Aufgabe ist seit {date(task.dueOn)} überfällig. Ein neues Datum muss heute oder später sein.</p>}
      <ErrorBox error={error} />
      <div className="row">
        <button disabled={busy}>{task ? 'Änderung speichern' : 'Aufgabe speichern'}</button>
        <button type="button" className="secondary" onClick={onCancel}>Abbrechen</button>
      </div>
    </form>
  )
}
