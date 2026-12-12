import { useState } from 'react'
import { api, date } from '../api'
import type { Member } from '../pages/Members'
import { ErrorBox, Field, useAction, useLoad } from '../ui'

type Motion = { id: string; memberId: string | null; title: string; text: string; submittedAt: string }

/** Motions to a general assembly (UC-B-04): the Präsidium enters what arrived in writing, until the deadline has passed. */
export default function Motions({ meetingId, closed }: { meetingId: string; closed: boolean }) {
  const empty = { title: '', text: '', memberId: '' }
  const [d, loadError, reload] = useLoad(() => api.get<{ motionDeadline: string | null; motions: Motion[] }>(`/api/meetings/${meetingId}/detail`), [meetingId])
  const [members] = useLoad(() => api.get<Member[]>('/api/members'))
  const [f, setF] = useState(empty)
  const [run, error, busy] = useAction(() => { setF(empty); reload() })
  if (!d) return <ErrorBox error={loadError} />
  const open = !closed && d.motionDeadline != null && new Date(d.motionDeadline) >= new Date()
  const name = (id: string | null) => { const m = members?.find(x => x.id === id); return m ? `${m.firstName} ${m.lastName}, ` : '' }

  return (
    <>
      <h3>Anträge</h3>
      {d.motionDeadline && <p className="muted">Antragsfrist {open ? 'bis' : 'war bis'} {new Date(d.motionDeadline).toLocaleString('de-AT', { dateStyle: 'medium', timeStyle: 'short' })}</p>}
      {d.motions.length === 0 ? <p className="muted">Keine Anträge eingelangt.</p> :
        <ul>{d.motions.map(m => <li key={m.id}><b>{m.title}</b> <span className="muted">({name(m.memberId)}eingetragen am {date(m.submittedAt)})</span>{m.text && <div className="pre">{m.text}</div>}</li>)}</ul>}
      {open && <form onSubmit={e => {
        e.preventDefault()
        void run(() => api.post(`/api/meetings/${meetingId}/motions`, { memberId: f.memberId || null, title: f.title, text: f.text }))
      }}>
        <div className="grid2">
          <Field label="Titel des Antrags"><input required maxLength={200} value={f.title} onChange={e => setF({ ...f, title: e.target.value })} /></Field>
          <Field label="Eingebracht von"><select value={f.memberId} onChange={e => setF({ ...f, memberId: e.target.value })}>
            <option value="">Präsidium</option>
            {(members ?? []).filter(m => m.status === 'Active').map(m => <option key={m.id} value={m.id}>{m.firstName} {m.lastName}</option>)}</select></Field>
        </div>
        <Field label="Text des Antrags"><textarea rows={4} maxLength={10000} value={f.text} onChange={e => setF({ ...f, text: e.target.value })} /></Field>
        <p className="muted">Als Datum gilt der heutige Tag. Bitte Anträge am Tag des Einlangens eintragen.</p>
        <button className="secondary" disabled={busy || !f.title.trim()}>Antrag eintragen</button>
      </form>}
      <ErrorBox error={error} />
    </>
  )
}
