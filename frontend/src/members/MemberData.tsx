import { useEffect, useRef, useState } from 'react'
import { Link } from 'react-router-dom'
import { api, date } from '../api'
import { ErrorBox, Field, useAction, useLoad } from '../ui'

type Values = {
  firstName: string; lastName: string; birthDate: string | null; callSign: string | null
  street: string | null; postalCode: string | null; city: string | null; phone: string | null; email: string
}
type MemberDataDto = Values & {
  version: string; login: string | null; requestedEmail: string | null
  history: { at: string; by: string; fields: string[]; reason: string }[]
}

const text: [keyof Values, string][] = [
  ['firstName', 'Vorname'], ['lastName', 'Nachname'], ['callSign', 'Rufzeichen'], ['phone', 'Telefon'],
  ['street', 'Straße und Hausnummer'], ['postalCode', 'PLZ'], ['city', 'Ort'], ['email', 'E-Mail'],
]

/** Personal data of a member, corrected by the Präsidium with a reason (UC-M-06, UC-P-03). */
export default function MemberData({ memberId, start, onChanged }: { memberId: string; start: boolean; onChanged: () => void }) {
  const [d, loadError, reload] = useLoad(() => api.get<MemberDataDto>(`/api/members/${memberId}/data`), [memberId])
  const [f, setF] = useState<(Values & { reason: string; version: string }) | null>(null)
  const [saved, setSaved] = useState(false)
  const [run, error, busy] = useAction(() => { setF(null); setSaved(true); reload(); onChanged() })
  const edit = () => {
    if (!d) return
    const { firstName, lastName, birthDate, callSign, street, postalCode, city, phone, email, version } = d
    setSaved(false)
    setF({ firstName, lastName, birthDate, callSign, street, postalCode, city, phone, email, version, reason: '' })
  }
  // The privacy page links to the open form.
  const started = useRef(false)
  useEffect(() => { if (start && d && !started.current) { started.current = true; edit() } })
  if (!d) return <ErrorBox error={loadError} />
  const address = [d.street, [d.postalCode, d.city].filter(Boolean).join(' ')].filter(Boolean).join(', ')

  return (
    <>
      <h3>Persönliche Daten</h3>
      {!f && <>
        <dl className="facts">
          <dt>Geboren am</dt><dd>{date(d.birthDate) || 'unbekannt'}</dd>
          <dt>Rufzeichen</dt><dd>{d.callSign ?? '–'}</dd>
          <dt>Adresse</dt><dd>{address || '–'}</dd>
          <dt>Telefon</dt><dd>{d.phone ?? '–'}</dd>
        </dl>
        {saved && <p className="ok" role="status">Die Daten sind korrigiert.</p>}
        <button className="secondary" onClick={edit}>Daten korrigieren …</button>
      </>}
      {f && <form onSubmit={e => { e.preventDefault(); void run(() => api.post(`/api/members/${memberId}/data`, f)) }}>
        <p className="muted">Trag nur ein, was das Mitglied dir gesagt hat oder was belegt ist. Abgeschlossene Protokolle und abgelegte Dokumente bleiben, wie sie sind.</p>
        <div className="grid2">
          {text.map(([key, label]) => (
            <Field key={key} label={label}><input type={key === 'email' ? 'email' : 'text'} required={key === 'firstName' || key === 'lastName' && !!d.lastName}
              value={f[key] ?? ''} onChange={e => setF({ ...f, [key]: e.target.value })} /></Field>))}
          <Field label="Geburtsdatum"><input type="date" value={f.birthDate ?? ''} onChange={e => setF({ ...f, birthDate: e.target.value || null })} /></Field>
        </div>
        {d.requestedEmail ? <p className="notice-line">Das Mitglied hat selbst die Adresse {d.requestedEmail} beantragt. Entscheide darüber zuerst unter <Link to="/zugaenge">Zugänge &amp; DSGVO</Link>.</p>
          : d.login && f.email !== d.email && <p className="notice-line">Das Mitglied hat den Login „{d.login}“. Er bleibt verknüpft. Die Adresse beim Anmeldedienst ändert sich hier nicht; das macht das Mitglied dort selbst.</p>}
        <Field label="Warum wird korrigiert? *"><input required maxLength={500} placeholder="z. B. Umzug, vom Mitglied am Telefon gemeldet" value={f.reason} onChange={e => setF({ ...f, reason: e.target.value })} /></Field>
        <p className="muted">Die Begründung steht auch in der Datenauskunft des Mitglieds. Die Änderung wird protokolliert.</p>
        <ErrorBox error={error} />
        <div className="row">
          <button disabled={busy || !f.reason.trim()}>Korrektur speichern</button>
          {error && <button type="button" className="secondary" disabled={busy} onClick={() => { setF(null); reload() }}>Verwerfen und neu laden</button>}
          <button type="button" className="link" disabled={busy} onClick={() => setF(null)}>Abbrechen</button>
        </div>
      </form>}
      {d.history.length > 0 && <details>
        <summary>Bisherige Korrekturen ({d.history.length})</summary>
        <ul>{d.history.map(h => <li key={h.at}>{date(h.at)}, {h.by}: {h.fields.join(', ')}. <span className="muted">{h.reason}</span></li>)}</ul>
      </details>}
    </>
  )
}
