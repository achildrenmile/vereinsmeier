import { useState } from 'react'
import { Link } from 'react-router-dom'
import { api, date } from '../api'
import { Badge, Card, ErrorBox, Field, useAction, useLoad } from '../ui'
import type { PhotoConsent } from '../privacy/model'
import MemberLifecycle from './MemberLifecycle'

export type Member = { id: string; number: number | null; firstName: string; lastName: string; email: string; callSign: string | null; type: string; status: string; feeCategory: string; appliedOn: string; entryDate: string | null; exitDate: string | null }
type Resolution = { id: string; label: string; title: string; outcome: string; body: string }

const statusText: Record<string, [string, 'ok' | 'warn' | 'bad' | 'neutral']> = {
  Applied: ['Antrag', 'warn'], Active: ['aktiv', 'ok'], Left: ['ausgetreten', 'neutral'], Rejected: ['abgelehnt', 'bad'],
}

export default function Members() {
  const [filter, setFilter] = useState('Active')
  const [members, error, reload] = useLoad(() => api.get<Member[]>(`/api/members${filter ? `?status=${filter}` : ''}`), [filter])
  const [photos] = useLoad(() => api.get<PhotoConsent[]>('/api/privacy/photo-consents'), [filter])
  const photo = new Map(photos?.map(p => [p.memberId, p]))
  const [resolutions] = useLoad(() => api.get<Resolution[]>('/api/resolutions'))
  const [selected, setSelected] = useState<Member | null>(null)
  const [q, setQ] = useState('')
  const shown = (members ?? []).filter(m => `${m.firstName} ${m.lastName} ${m.email} ${m.callSign ?? ''}`.toLowerCase().includes(q.toLowerCase()))

  return (
    <>
      <Card title="Mitglieder" actions={
        <select aria-label="Status" value={filter} onChange={e => setFilter(e.target.value)}>
          <option value="Active">aktiv</option><option value="Applied">Anträge (vor dem Online-Antrag)</option><option value="Left">ausgetreten</option><option value="">alle</option>
        </select>}>
        <input type="search" aria-label="Mitglieder suchen" placeholder="Suchen …" value={q} onChange={e => setQ(e.target.value)} />
        <ErrorBox error={error} />
        <table>
          <thead><tr><th>Nr.</th><th>Name</th><th className="hide-sm">E-Mail</th><th>Art</th><th>Status</th><th>Fotos</th></tr></thead>
          <tbody>
            {shown.map(m => (
              <tr key={m.id} onClick={() => setSelected(m)} className="clickable">
                <td>{m.number ?? '–'}</td>
                <td>{m.firstName} {m.lastName}{m.callSign && <span className="muted"> {m.callSign}</span>}</td>
                <td className="hide-sm">{m.email}</td>
                <td>{m.type === 'Ordinary' ? 'ordentlich' : 'Förder'}</td>
                <td><Badge tone={statusText[m.status]?.[1]}>{statusText[m.status]?.[0] ?? m.status}</Badge></td>
                <td>{photos && <PhotoBadge consent={photo.get(m.id)} />}</td>
              </tr>
            ))}
          </tbody>
        </table>
        <p className="muted">Neue Mitglieder kommen über den <a href="/antrag" target="_blank">Online-Antrag</a> und werden unter <Link to="/antraege">Anträge</Link> angenommen oder abgelehnt. Hier erscheinen sie, sobald der erste Beitrag bezahlt ist.</p>
      </Card>
      {selected && <MemberDetail m={selected} resolutions={resolutions ?? []} onDone={() => { setSelected(null); reload() }} />}
    </>
  )
}

/** Photo consent: only "ja" allows publishing photos. */
function PhotoBadge({ consent }: { consent?: PhotoConsent }) {
  if (consent?.state === 'Given') return <Badge tone="ok">ja</Badge>
  return consent?.state === 'Withdrawn' ? <Badge tone="bad">widerrufen</Badge> : <Badge>keine</Badge>
}

function MemberDetail({ m, resolutions, onDone }: { m: Member; resolutions: Resolution[]; onDone: () => void }) {
  const adopted = resolutions.filter(r => r.outcome === 'Adopted' && r.body === 'Praesidium')
  const [resolutionId, setResolutionId] = useState(adopted[0]?.id ?? '')
  const [type, setType] = useState('Supporting')
  const [exitReason, setExitReason] = useState('Voluntary')
  const [exitDate, setExitDate] = useState(new Date().toISOString().slice(0, 10))
  const [run, error, busy] = useAction(onDone)

  return (
    <Card title={`${m.firstName} ${m.lastName}`} actions={<button className="link" onClick={onDone}>Schließen</button>}>
      <dl className="facts">
        <dt>E-Mail</dt><dd>{m.email}</dd>
        <dt>Beitrag</dt><dd>{m.feeCategory}</dd>
        <dt>Antrag</dt><dd>{date(m.appliedOn)}</dd>
        {m.entryDate && <><dt>Eintritt</dt><dd>{date(m.entryDate)}</dd></>}
        {m.exitDate && <><dt>Austritt</dt><dd>{date(m.exitDate)}</dd></>}
      </dl>
      {m.status === 'Applied' && <>
        <h3>Aufnahme</h3>
        <p className="muted">Dieser Antrag stammt aus der Zeit vor dem Online-Antrag und wird noch mit einem Beschluss entschieden.</p>
        {adopted.length === 0 ? <p className="muted">Zuerst den Aufnahmebeschluss unter „Beschlüsse“ erfassen.</p> : <>
          <Field label="Beschluss"><select value={resolutionId} onChange={e => setResolutionId(e.target.value)}>
            {adopted.map(r => <option key={r.id} value={r.id}>{r.label} {r.title}</option>)}</select></Field>
          <Field label="Art"><select value={type} onChange={e => setType(e.target.value)}>
            <option value="Supporting">Fördermitglied</option><option value="Ordinary">ordentliches Mitglied</option></select></Field>
          <div className="row">
            <button disabled={busy} onClick={() => run(() => api.post(`/api/members/${m.id}/admit`, { resolutionId, type }))}>Aufnehmen</button>
            <button className="secondary" disabled={busy} onClick={() => run(() => api.post(`/api/members/${m.id}/reject`, { resolutionId }))}>Ablehnen</button>
          </div>
        </>}
      </>}
      {m.status === 'Active' && <>
        <h3>Austritt / Beendigung</h3>
        <div className="grid2">
          <Field label="Grund"><select value={exitReason} onChange={e => setExitReason(e.target.value)}>
            <option value="Voluntary">Austritt</option><option value="Arrears">Beitragsrückstand (Beschluss)</option>
            <option value="Expelled">Ausschluss (Beschluss)</option><option value="Deceased">verstorben</option></select></Field>
          <Field label="Datum"><input type="date" value={exitDate} onChange={e => setExitDate(e.target.value)} /></Field>
        </div>
        {(exitReason === 'Arrears' || exitReason === 'Expelled') && <Field label="Beschluss"><select value={resolutionId} onChange={e => setResolutionId(e.target.value)}>
          {adopted.map(r => <option key={r.id} value={r.id}>{r.label} {r.title}</option>)}</select></Field>}
        <button className="secondary" disabled={busy} onClick={() => run(() => api.post(`/api/members/${m.id}/exit`, {
          reason: exitReason, date: exitDate, resolutionId: exitReason === 'Arrears' || exitReason === 'Expelled' ? resolutionId : null,
        }))}>Beenden</button>
      </>}
      {(m.status === 'Active' || m.status === 'Left') && <MemberLifecycle key={m.id} memberId={m.id} resolutions={resolutions} />}
      <ErrorBox error={error} />
    </Card>
  )
}
