import { useState } from 'react'
import { Link } from 'react-router-dom'
import { api, ApiError, date, eur, openFile, today } from '../api'
import { Badge, Card, ErrorBox, Field, useAction, useLoad } from '../ui'
import { ReasonHint } from './ExitForm'

type Reason = { text: string; writtenAt: string; writtenBy: string }
type Ending = {
  reason: string; resolutionId: string; resolutionLabel: string; resolutionDate: string; meetingOn: string; recordedAt: string; recordedBy: string
  reasons: Reason[]; informedOn: string | null; informedBy: string | null; informedRecordedBy: string | null; noticeFailed: boolean; noticeOpen: boolean; canMail: boolean
}
type Mail = { to: string; subject: string; body: string; fileName: string }
type Attention = {
  arrears: { claimId: string; memberId: string; number: number | null; name: string; year: number; outstanding: number; endingFrom: string | null; unreached: string | null; notSent: boolean }[]
  notices: { memberId: string; name: string; number: number | null; resolutionDate: string; failed: boolean }[]
}

const kindText: Record<string, string> = { Arrears: 'Beendigung wegen Beitragsrückstand', Expelled: 'Ausschluss' }
const wayText: Record<string, string> = { Email: 'per E-Mail', Letter: 'per Brief', HandedOver: 'persönlich übergeben' }

/** Reason, letter and written information after the club ended a membership (UC-M-05). Only for the Präsidium. */
export default function Ending({ memberId }: { memberId: string }) {
  // Exits from before the reason was stored have a letter, but no record.
  const [e, loadError, reload] = useLoad(() => api.get<Ending>(`/api/members/${memberId}/ending`).catch(x => { if (x instanceof ApiError && x.status === 404) return null; throw x }), [memberId])
  const [edit, setEdit] = useState<string | null>(null)
  const [mail, setMail] = useState<Mail | null>(null)
  const [informed, setInformed] = useState({ on: today(), by: 'Letter' })
  const [run, error, busy] = useAction(() => { setEdit(null); setMail(null); reload() })
  const [open, openError] = useAction()
  const base = `/api/members/${memberId}/ending`
  const letter = <button className="secondary" onClick={() => open(() => openFile(`/api/members/${memberId}/termination-letter.pdf`))}>Schreiben (PDF)</button>
  if (!e) return <><h3>Beendigung durch den Verein</h3><ErrorBox error={loadError ?? openError} />{letter}</>

  return (
    <>
      <h3>{kindText[e.reason] ?? e.reason}</h3>
      <dl className="facts">
        <dt>Beschluss</dt><dd>{e.resolutionLabel}, Sitzung vom {date(e.meetingOn)}</dd>
        <dt>Eingetragen</dt><dd>am {date(e.recordedAt)} von {e.recordedBy}</dd>
      </dl>
      <p><strong>Begründung</strong></p>
      {edit === null ? <>
        <p className="pre">{e.reasons[0]?.text}</p>
        <button className="link" onClick={() => setEdit(e.reasons[0]?.text ?? '')}>Begründung korrigieren</button>
      </> : <>
        <Field label="Begründung"><textarea rows={5} maxLength={4000} value={edit} onChange={x => setEdit(x.target.value)} /></Field>
        <ReasonHint />
        <p className="muted">Die bisherige Fassung bleibt für das Präsidium sichtbar.</p>
        <div className="row">
          <button disabled={busy || !edit.trim() || edit.trim() === e.reasons[0]?.text} onClick={() => run(() => api.post(`${base}/reason`, { text: edit }))}>Korrektur speichern</button>
          <button className="link" onClick={() => setEdit(null)}>Abbrechen</button>
        </div>
      </>}
      {e.reasons.length > 1 && <details><summary>Frühere Fassungen ({e.reasons.length - 1})</summary>
        {e.reasons.slice(1).map(r => <div key={r.writtenAt}><p className="muted">{date(r.writtenAt)}, {r.writtenBy}</p><p className="pre">{r.text}</p></div>)}</details>}

      <p><strong>Information an das Mitglied</strong></p>
      {e.noticeFailed ? <p className="warning">Die E-Mail vom {date(e.informedOn)} konnte nicht zugestellt werden. Bitte das Mitglied auf anderem Weg informieren.</p>
        : e.informedOn ? <p>Informiert am {date(e.informedOn)} {wayText[e.informedBy ?? ''] ?? ''}, vermerkt von {e.informedRecordedBy}.</p>
          : e.noticeOpen ? <p className="warning">Das Mitglied muss schriftlich über den Ausschluss informiert werden. Das ist noch nicht vermerkt.</p>
            : <p className="muted">Noch keine Information vermerkt. Das Schreiben ist ein Angebot und laut Statuten nicht nötig.</p>}
      <div className="row">
        {letter}
        {e.canMail && !mail && <button className="secondary" disabled={busy} onClick={() => open(async () => setMail(await api.get<Mail>(`${base}/mail`)))}>E-Mail vorbereiten</button>}
      </div>
      {mail && <div className="notice">
        <p>An: {mail.to}<br />Betreff: {mail.subject}<br />Anhang: {mail.fileName}</p>
        <pre className="preview">{mail.body}</pre>
        <div className="row">
          <button disabled={busy} onClick={() => run(() => api.post(`${base}/mail`))}>E-Mail jetzt senden</button>
          <button className="link" onClick={() => setMail(null)}>Abbrechen</button>
        </div>
      </div>}
      <details><summary>Information von Hand vermerken</summary>
        <div className="grid2">
          <Field label="Informiert am"><input type="date" min={e.resolutionDate} max={today()} value={informed.on} onChange={x => setInformed({ ...informed, on: x.target.value })} /></Field>
          <Field label="Weg"><select value={informed.by} onChange={x => setInformed({ ...informed, by: x.target.value })}>{Object.entries(wayText).map(([k, v]) => <option key={k} value={k}>{v}</option>)}</select></Field>
        </div>
        <button className="secondary" disabled={busy || !informed.on} onClick={() => run(() => api.post(`${base}/informed`, informed))}>Information vermerken</button>
      </details>
      <ErrorBox error={error ?? openError ?? loadError} />
    </>
  )
}

/** Dashboard of the Präsidium: open claims after the last reminder, and expulsions the member was not told about. */
export function EndingAttention() {
  const [d, error] = useLoad(() => api.get<Attention>('/api/members/endings/attention'))
  if (!d) return <ErrorBox error={error} />
  const number = (n: number | null) => n != null && <span className="muted"> (Nr. {n})</span>
  const arrears = d.arrears.filter(a => !a.notSent)
  const notSent = d.arrears.filter(a => a.notSent)
  return <>
    {notSent.length > 0 && <Card title="Zahlungsziel vorbei, Vorschreibung nicht versendet">
      <p className="muted">Diese Mitglieder haben die Vorschreibung noch nicht bekommen. Bis dahin läuft keine Frist.</p>
      <ul className="plain">{notSent.map(a => <li key={a.claimId} className="choice">
        <div>{a.name}{number(a.number)}: {eur(a.outstanding)} für {a.year}</div>
        <Link className="tap" to={`/beitraege?jahr=${a.year}`}>Versenden</Link></li>)}</ul>
    </Card>}
    {d.notices.length > 0 && <Card title="Ausschluss: Information offen">
      <p className="muted">Das Mitglied muss schriftlich über den Beschluss informiert werden.</p>
      <ul className="plain">{d.notices.map(n => <li key={n.memberId} className="choice">
        <div>{n.name}{number(n.number)}: Beschluss vom {date(n.resolutionDate)}{n.failed && <> <Badge tone="bad">E-Mail nicht zugestellt</Badge></>}</div>
        <Link className="tap" to={`/mitglieder?mitglied=${n.memberId}`}>Öffnen</Link></li>)}</ul>
    </Card>}
    {arrears.length > 0 && <Card title="Beitrag offen nach der letzten Mahnung" actions={<Link className="tap" to="/sitzungen">Zu den Sitzungen</Link>}>
      <p className="muted">Nichts endet von selbst. Eine Beendigung braucht einen Beschluss in einer Präsidiumssitzung.</p>
      <ul className="plain">{arrears.map(a => <li key={a.claimId} className="choice">
        <div>{a.name}{number(a.number)}: {eur(a.outstanding)} für {a.year} offen. {a.endingFrom ? `Beendigung laut Statuten ab ${date(a.endingFrom)} möglich.` : 'Die Frist für eine Beendigung hat noch nicht begonnen.'}
          {a.unreached && <> <Badge tone="warn">nicht erreicht</Badge> <span className="muted">{a.unreached}</span></>}</div>
        <Link className="tap" to={`/mitglieder?mitglied=${a.memberId}`}>Öffnen</Link></li>)}</ul>
    </Card>}
    <ErrorBox error={error} />
  </>
}
