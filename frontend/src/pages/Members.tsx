import { useState } from 'react'
import { Link } from 'react-router-dom'
import { api, date, download, today } from '../api'
import { memberTypes, typeLabel, typePlural, typeShort, type MemberTypeInfo } from '../memberTypes'
import { useFormOpen } from '../applications/model'
import { Badge, Card, ErrorBox, Field, useAction, useLoad } from '../ui'
import type { PhotoConsent } from '../privacy/model'
import MemberLifecycle from './MemberLifecycle'

export type Member = { id: string; number: number | null; firstName: string; lastName: string; email: string; callSign: string | null; type: string; status: string; feeCategory: string; appliedOn: string | null; entryDate: string | null; exitDate: string | null; takenOverAt: string | null; takenOverBy: string | null }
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
  const formOpen = useFormOpen()
  const [selected, setSelected] = useState<Member | null>(null)
  const [q, setQ] = useState('')
  const [type, setType] = useState('')
  const [sort, setSort] = useState<'number' | 'name' | 'type'>('number')
  const [run, downloadError, busy] = useAction()
  const byName = (a: Member, b: Member) => `${a.lastName} ${a.firstName}`.localeCompare(`${b.lastName} ${b.firstName}`, 'de')
  const order = { number: (a: Member, b: Member) => (a.number ?? Infinity) - (b.number ?? Infinity) || byName(a, b), name: byName,
    type: (a: Member, b: Member) => typeShort(a.type).localeCompare(typeShort(b.type), 'de') || byName(a, b) }
  const shown = (members ?? []).filter(m => (!type || m.type === type)
    && `${m.firstName} ${m.lastName} ${m.email} ${m.callSign ?? ''}`.toLowerCase().includes(q.toLowerCase())).sort(order[sort])
  const csv = new URLSearchParams(Object.entries({ status: filter, type, q }).filter(([, v]) => v))
  const head = (key: typeof sort, label: string) => (
    <th aria-sort={sort === key ? 'ascending' : undefined}><button className="link sort" onClick={() => setSort(key)}>{label}{sort === key && ' ↑'}</button></th>
  )

  return (
    <>
      <Card title="Mitglieder" actions={
        <select aria-label="Status" value={filter} onChange={e => setFilter(e.target.value)}>
          <option value="Active">aktiv</option><option value="Applied">Anträge (vor dem Online-Antrag)</option><option value="Left">ausgetreten</option><option value="">alle</option>
        </select>}>
        <input type="search" aria-label="Mitglieder suchen" placeholder="Suchen …" value={q} onChange={e => setQ(e.target.value)} />
        <div className="chips" role="group" aria-label="Nach Mitgliedsart filtern">
          {['', ...memberTypes].map(t => <button key={t} className={type === t ? '' : 'secondary'} aria-pressed={type === t} onClick={() => setType(t)}>
            {t ? typePlural(t) : 'Alle Arten'} ({(members ?? []).filter(m => !t || m.type === t).length})</button>)}
        </div>
        <ErrorBox error={error ?? downloadError} />
        <table>
          <thead><tr>{head('number', 'Nr.')}{head('name', 'Name')}<th className="hide-sm">E-Mail</th>{head('type', 'Art')}<th>Status</th><th className="hide-sm">Fotos</th></tr></thead>
          <tbody>
            {shown.map(m => (
              <tr key={m.id} onClick={() => setSelected(m)} className="clickable">
                <td>{m.number ?? '–'}</td>
                <td>{m.firstName} {m.lastName}{m.callSign && <span className="muted"> {m.callSign}</span>}
                  {photos && <div className="only-sm muted">Fotos: <PhotoBadge consent={photo.get(m.id)} /></div>}</td>
                <td className="hide-sm">{m.email}</td>
                <td><Badge>{typeShort(m.type)}</Badge></td>
                <td><Badge tone={statusText[m.status]?.[1]}>{statusText[m.status]?.[0] ?? m.status}</Badge></td>
                <td className="hide-sm">{photos && <PhotoBadge consent={photo.get(m.id)} />}</td>
              </tr>
            ))}
          </tbody>
        </table>
        <button className="secondary" disabled={busy} onClick={() => run(() => download(`/api/members/export.csv?${csv}`, 'mitglieder.csv'))}>Liste als CSV</button>
        <p className="muted">Neue Mitglieder kommen über den <a href="/antrag" target="_blank">Online-Antrag</a>{formOpen === false && ' (derzeit geschlossen)'} und werden unter <Link to="/antraege">Anträge</Link> angenommen oder abgelehnt. Hier erscheinen sie, sobald sie Mitglied sind: bei kostenloser Mitgliedschaft mit der Annahme, sonst sobald der erste Beitrag bezahlt ist.</p>
      </Card>
      {selected && <MemberDetail key={selected.id} m={members?.find(x => x.id === selected.id) ?? selected} onChanged={reload} resolutions={resolutions ?? []} onDone={() => { setSelected(null); reload() }} />}
    </>
  )
}

/** Photo consent: only "ja" allows publishing photos. */
function PhotoBadge({ consent }: { consent?: PhotoConsent }) {
  if (consent?.state === 'Given') return <Badge tone="ok">ja</Badge>
  return consent?.state === 'Withdrawn' ? <Badge tone="bad">widerrufen</Badge> : <Badge>keine</Badge>
}

/** The date of an admission in the app is fixed; one from older lists can be entered or corrected. */
function EntryDate({ m, onChanged }: { m: Member; onChanged: () => void }) {
  const [value, setValue] = useState<string | null>(null)
  const [run, error, busy] = useAction(() => { setValue(null); onChanged() })
  const save = (d: string | null) => run(() => api.put(`/api/members/${m.id}/entry-date`, { date: d }))
  const shown = date(m.entryDate) || 'unbekannt'
  if (value === null) return <>{shown}{(m.takenOverAt || !m.entryDate) && <button className="link" onClick={() => setValue(m.entryDate ?? '')}>Eintrittsdatum {m.entryDate ? 'korrigieren' : 'eintragen'}</button>}</>
  return (
    <form onSubmit={e => { e.preventDefault(); void save(value) }}>
      <input type="date" required autoFocus aria-label="Eintrittsdatum" value={value} onChange={e => setValue(e.target.value)} />
      <div className="muted">Nur das echte Datum eintragen, nichts schätzen. Die Änderung wird protokolliert.</div>
      <button disabled={busy || !value}>Speichern</button>
      {m.entryDate && <button type="button" className="secondary" disabled={busy} onClick={() => save(null)}>Als unbekannt speichern</button>}
      <button type="button" className="link" onClick={() => setValue(null)}>Abbrechen</button>
      <ErrorBox error={error} />
    </form>
  )
}

function MemberDetail({ m, resolutions, onDone, onChanged }: { m: Member; resolutions: Resolution[]; onDone: () => void; onChanged: () => void }) {
  const adopted = resolutions.filter(r => r.outcome === 'Adopted' && r.body === 'Praesidium')
  const [resolutionId, setResolutionId] = useState(adopted[0]?.id ?? '')
  const [type, setType] = useState('Supporting')
  const [types] = useLoad(() => api.get<MemberTypeInfo[]>('/api/member-types'))
  const [exitReason, setExitReason] = useState('Voluntary')
  const [exitDate, setExitDate] = useState(today())
  const [confirming, setConfirming] = useState(false)
  const needsResolution = exitReason === 'Arrears' || exitReason === 'Expelled'
  const [run, error, busy] = useAction(onDone)

  return (
    <Card title={`${m.firstName} ${m.lastName}`} actions={<button className="link" onClick={onDone}>Schließen</button>}>
      <dl className="facts">
        <dt>E-Mail</dt><dd>{m.email}</dd>
        <dt>Mitgliedsart</dt><dd>{typeLabel(m.type)}</dd>
        <dt>Beitrag</dt><dd>{m.feeCategory}</dd>
        {m.appliedOn && <><dt>Antrag</dt><dd>{date(m.appliedOn)}</dd></>}
        {m.takenOverAt && <><dt>Übernommen</dt><dd>am {date(m.takenOverAt)}{m.takenOverBy && ` von ${m.takenOverBy}`}</dd></>}
        {(m.status === 'Active' || m.status === 'Left') && <><dt>Eintritt</dt><dd><EntryDate m={m} onChanged={onChanged} /></dd></>}
        {m.exitDate && <><dt>Ende der Mitgliedschaft</dt><dd>{date(m.exitDate)}</dd></>}
      </dl>
      {m.status === 'Applied' && <>
        <h3>Aufnahme</h3>
        <p className="muted">Dieser Antrag stammt aus der Zeit vor dem Online-Antrag und wird noch mit einem Beschluss entschieden.</p>
        {adopted.length === 0 ? <p className="muted">Zuerst den Aufnahmebeschluss unter <Link to="/beschluesse">Beschlüsse</Link> erfassen.</p> : <>
          <Field label="Beschluss"><select value={resolutionId} onChange={e => setResolutionId(e.target.value)}>
            {adopted.map(r => <option key={r.id} value={r.id}>{r.label} {r.title}</option>)}</select></Field>
          <Field label="Art"><select value={type} onChange={e => setType(e.target.value)}>
            <option value="Supporting">{typeLabel('Supporting')}</option>
            {types?.some(t => t.type === 'Ordinary' && t.decidedBy === 'Praesidium') && <option value="Ordinary">{typeLabel('Ordinary')}</option>}</select></Field>
          <div className="row">
            <button disabled={busy} onClick={() => run(() => api.post(`/api/members/${m.id}/admit`, { resolutionId, type }))}>Aufnehmen</button>
            <button className="secondary" disabled={busy} onClick={() => run(() => api.post(`/api/members/${m.id}/reject`, { resolutionId }))}>Ablehnen</button>
          </div>
        </>}
      </>}
      {m.status === 'Active' && <>
        <h3>Austritt oder Beendigung</h3>
        <p className="muted">Austritt: das Mitglied tritt von sich aus aus. Beendigung: der Verein beendet die Mitgliedschaft.</p>
        <div className="grid2">
          <Field label="Grund"><select value={exitReason} onChange={e => { setExitReason(e.target.value); setConfirming(false) }}>
            <option value="Voluntary">Austritt (das Mitglied tritt aus)</option><option value="Arrears">Beendigung wegen Beitragsrückstand (Beschluss)</option>
            <option value="Expelled">Beendigung durch Ausschluss (Beschluss)</option><option value="Deceased">verstorben</option></select></Field>
          <Field label="Datum"><input type="date" value={exitDate} onChange={e => { setExitDate(e.target.value); setConfirming(false) }} /></Field>
        </div>
        {needsResolution && (adopted.length === 0
          ? <p className="warning">Dafür ist ein angenommener Beschluss des Präsidiums nötig. Bitte zuerst unter <Link to="/beschluesse">Beschlüsse</Link> erfassen.</p>
          : <Field label="Beschluss des Präsidiums"><select value={resolutionId} onChange={e => setResolutionId(e.target.value)}>
            {adopted.map(r => <option key={r.id} value={r.id}>{r.label} {r.title}</option>)}</select></Field>)}
        {!confirming && <button className="secondary" disabled={needsResolution && !resolutionId} onClick={() => setConfirming(true)}>{exitReason === 'Voluntary' ? 'Austritt erfassen …' : 'Mitgliedschaft beenden …'}</button>}
        {confirming && <>
          <p className="warning">{m.firstName} {m.lastName} ist ab {date(exitDate)} kein aktives Mitglied mehr. Das lässt sich nicht rückgängig machen.</p>
          <div className="row">
            <button disabled={busy} onClick={() => run(() => api.post(`/api/members/${m.id}/exit`, {
              reason: exitReason, date: exitDate, resolutionId: needsResolution ? resolutionId : null,
            }))}>Endgültig eintragen</button>
            <button className="secondary" disabled={busy} onClick={() => setConfirming(false)}>Abbrechen</button>
          </div>
        </>}
      </>}
      {(m.status === 'Active' || m.status === 'Left') && <MemberLifecycle key={m.id} memberId={m.id} resolutions={resolutions} onChanged={onChanged} />}
      <ErrorBox error={error} />
    </Card>
  )
}
