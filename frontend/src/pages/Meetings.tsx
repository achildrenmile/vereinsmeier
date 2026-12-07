import { useState } from 'react'
import { api } from '../api'
import type { Member } from './Members'
import { Badge, Card, ErrorBox, Field, useAction, useLoad } from '../ui'

type Meeting = { id: string; body: string; startsAt: string; location: string | null; onlineLink: string | null; agenda: string[]; invitationSentAt: string | null; invitedCount: number; presentMemberIds: string[]; closedAt: string | null }

const bodyText = (b: string) => (b === 'GeneralAssembly' ? 'Generalversammlung' : 'Präsidiumssitzung')
const dt = (s: string) => new Date(s).toLocaleString('de-AT', { dateStyle: 'medium', timeStyle: 'short' })

export default function Meetings() {
  const [list, error, reload] = useLoad(() => api.get<Meeting[]>('/api/meetings'))
  const [open, setOpen] = useState<Meeting | null>(null)
  const [f, setF] = useState({ body: 'Praesidium', startsAt: '', location: '', onlineLink: '', agenda: '' })
  const [run, actionError, busy] = useAction(reload)

  return (
    <>
      <Card title="Neue Sitzung">
        <div className="grid2">
          <Field label="Art"><select value={f.body} onChange={e => setF({ ...f, body: e.target.value })}>
            <option value="Praesidium">Präsidiumssitzung</option><option value="GeneralAssembly">Generalversammlung</option></select></Field>
          <Field label="Beginn"><input type="datetime-local" value={f.startsAt} onChange={e => setF({ ...f, startsAt: e.target.value })} /></Field>
          <Field label="Ort"><input value={f.location} onChange={e => setF({ ...f, location: e.target.value })} /></Field>
          <Field label="Online-Link"><input value={f.onlineLink} onChange={e => setF({ ...f, onlineLink: e.target.value })} /></Field>
        </div>
        <Field label="Tagesordnung (ein Punkt pro Zeile)"><textarea rows={5} value={f.agenda} onChange={e => setF({ ...f, agenda: e.target.value })} /></Field>
        {f.body === 'GeneralAssembly' && <p className="muted">Die Einladung geht an alle aktiven Mitglieder (auch Fördermitglieder) und muss mindestens 14 Tage vorher raus.</p>}
        <ErrorBox error={actionError} />
        <button disabled={busy} onClick={() => run(() => api.post('/api/meetings', {
          body: f.body, startsAt: new Date(f.startsAt).toISOString(), location: f.location || null, onlineLink: f.onlineLink || null,
          agenda: f.agenda.split('\n').map(s => s.trim()).filter(Boolean),
        }))}>Anlegen</button>
      </Card>
      <Card title="Sitzungen">
        <ErrorBox error={error} />
        <table><tbody>{(list ?? []).map(m => (
          <tr key={m.id} className="clickable" onClick={() => setOpen(m)}>
            <td>{dt(m.startsAt)}</td><td>{bodyText(m.body)}</td>
            <td>{m.closedAt ? <Badge>abgeschlossen</Badge> : m.invitationSentAt ? <Badge tone="ok">eingeladen ({m.invitedCount})</Badge> : <Badge tone="warn">nicht eingeladen</Badge>}</td>
          </tr>))}</tbody></table>
      </Card>
      {open && <MeetingDetail key={open.id} m={open} onDone={() => { setOpen(null); reload() }} />}
    </>
  )
}

function MeetingDetail({ m, onDone }: { m: Meeting; onDone: () => void }) {
  const [preview] = useLoad(() => api.get<{ text: string; invitees: number }>(`/api/meetings/${m.id}/invitation-preview`))
  const [members] = useLoad(() => api.get<Member[]>('/api/members?status=Active'))
  const [present, setPresent] = useState<string[]>(m.presentMemberIds)
  const [r, setR] = useState({ title: '', yes: 0, no: 0, abstain: 0, all: false })
  const [minutes, setMinutes] = useState('')
  const [run, error, busy] = useAction()
  const toggle = (id: string) => setPresent(p => (p.includes(id) ? p.filter(x => x !== id) : [...p, id]))

  return (
    <Card title={`${bodyText(m.body)} ${dt(m.startsAt)}`} actions={<button className="link" onClick={onDone}>Schließen</button>}>
      {!m.invitationSentAt && preview && <>
        <h3>Einladung ({preview.invitees} Empfänger)</h3>
        <pre className="preview">{preview.text}</pre>
        <button disabled={busy} onClick={() => run(async () => { await api.post(`/api/meetings/${m.id}/invite`); onDone() })}>Einladung per E-Mail senden</button>
      </>}
      {m.invitationSentAt && !m.closedAt && <>
        <h3>Anwesenheit</h3>
        <div className="checks">{(members ?? []).map(x => (
          <label key={x.id} className="check"><input type="checkbox" checked={present.includes(x.id)} onChange={() => toggle(x.id)} />
            {x.firstName} {x.lastName} <span className="muted">{x.type === 'Ordinary' ? 'ordentlich' : 'Förder'}</span></label>))}</div>
        <button className="secondary" disabled={busy} onClick={() => run(() => api.put(`/api/meetings/${m.id}/attendance`, present))}>Anwesenheit speichern</button>
        <h3>Beschluss</h3>
        <Field label="Titel"><input value={r.title} onChange={e => setR({ ...r, title: e.target.value })} /></Field>
        <div className="grid3">
          <Field label="Ja"><input type="number" min={0} value={r.yes} onChange={e => setR({ ...r, yes: +e.target.value })} /></Field>
          <Field label="Nein"><input type="number" min={0} value={r.no} onChange={e => setR({ ...r, no: +e.target.value })} /></Field>
          <Field label="Enthaltung"><input type="number" min={0} value={r.abstain} onChange={e => setR({ ...r, abstain: +e.target.value })} /></Field>
        </div>
        {m.body === 'Praesidium' && <label className="check"><input type="checkbox" checked={r.all} onChange={e => setR({ ...r, all: e.target.checked })} />
          Geschäft mit einem Präsidiumsmitglied (Zustimmung aller nötig)</label>}
        <button disabled={busy || !r.title} onClick={() => run(async () => {
          await api.post(`/api/meetings/${m.id}/resolutions`, { title: r.title, text: '', yes: r.yes, no: r.no, abstain: r.abstain, chairVotedYes: null, requiresAllPraesidium: r.all })
          setR({ title: '', yes: 0, no: 0, abstain: 0, all: false })
        })}>Beschluss speichern</button>
        <h3>Protokoll und Abschluss</h3>
        <textarea rows={8} value={minutes} onChange={e => setMinutes(e.target.value)} />
        <button className="secondary" disabled={busy || !minutes} onClick={() => run(async () => { await api.post(`/api/meetings/${m.id}/close`, { minutes }); onDone() })}>Sitzung abschließen</button>
      </>}
      <ErrorBox error={error} />
    </Card>
  )
}
