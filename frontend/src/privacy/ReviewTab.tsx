import { useState } from 'react'
import { Link } from 'react-router-dom'
import { api, date, download } from '../api'
import { Badge, Card, ErrorBox, Field, useAction, useLoad } from '../ui'
import { dateTime, type Review, type ReviewAssessment, type ReviewListItem, type ReviewStatus, type SecurityCheck } from './model'
import { Area, Confirm } from './shared'

const base = '/api/privacy/reviews'

/** Yearly review of data protection (UC-P-06): checklist with what the app knows, assessment with reasons, history. */
export default function ReviewTab() {
  const [status, error, reloadStatus] = useLoad(() => api.get<ReviewStatus>(`${base}/status`))
  const [list, listError, reloadList] = useLoad(() => api.get<ReviewListItem[]>(base))
  const [shown, setShown] = useState<string | null>(null)
  const [saves, setSaves] = useState(0)
  const [run, actionError, busy] = useAction()
  const reload = () => { reloadStatus(); reloadList() }
  const id = shown ?? status?.draftId ?? null
  return (
    <>
      <Card title="Jahresprüfung Datenschutz">
        <ErrorBox error={error ?? listError ?? actionError} />
        {status && <p className={status.state === 'Current' ? 'ok' : 'warning'} role="status">{status.message}</p>}
        <p>Einmal im Jahr prüft die Kontaktperson mit dieser Checkliste, ob der Datenschutz im Verein noch stimmt. Die App zeigt, was sie weiß. Abhaken und entscheiden tut eine Person. Eine abgeschlossene Prüfung lässt sich nicht mehr ändern, im nächsten Jahr beginnst du eine neue.</p>
        {status && !status.draftId && <button disabled={busy} onClick={() => run(async () => { const r = await api.post<Review>(base); setShown(r.id); reload() })}>Neue Prüfung beginnen</button>}
      </Card>
      {status && <Card title="Sicherheitstest und Härtungscheck">
        <p className="muted">Einmal im Jahr testet jemand die App auf Sicherheit und überprüft die Einstellungen des Servers. Die App kann das nicht sehen. Trag hier ein, wann es zuletzt gemacht wurde. Nach zwölf Monaten erinnert die App per E-Mail.</p>
        {status.security.map(c => <SecurityEntry key={c.kind + c.recordedAt} c={c} onSaved={() => { reload(); setSaves(n => n + 1) }} />)}
      </Card>}
      {id && <ReviewView key={id} id={id} version={saves} onChange={reload} onClose={() => { setShown(null); reload() }} />}
      <Card title="Bisherige Prüfungen">
        {list?.length === 0 && <p className="muted">Noch keine Prüfung.</p>}
        {list?.map(r => <p key={r.id} className="choice">
          <span>Prüfung {r.number}: {r.completed ? <>abgeschlossen am {date(r.completedOn!)} von {r.completedBy}, gültig bis {date(r.validUntil!)}</> : <>begonnen am {date(r.startedOn)}, <Badge tone="warn">offen</Badge></>}</span>
          <button className="secondary" onClick={() => setShown(r.id)}>Ansehen</button>
        </p>)}
      </Card>
    </>
  )
}

function SecurityEntry({ c, onSaved }: { c: SecurityCheck; onSaved: () => void }) {
  const [doneOn, setDoneOn] = useState('')
  const [note, setNote] = useState('')
  const [run, error, busy] = useAction()
  return (
    <fieldset className="card">
      <legend>{c.label}</legend>
      <p className={c.overdue ? 'warning' : 'ok'}>{c.message}</p>
      {c.recordedBy && <p className="muted">Eingetragen am {dateTime(c.recordedAt!)} von {c.recordedBy}{c.note && `. ${c.note}`}</p>}
      <div className="grid2">
        <Field label={c.kind === 'SecurityTest' ? 'Datum des letzten Sicherheitstests' : 'Datum des letzten Härtungschecks'}><input type="date" value={doneOn} onChange={e => setDoneOn(e.target.value)} /></Field>
        <Field label="Notiz (optional)"><input maxLength={1000} value={note} onChange={e => setNote(e.target.value)} placeholder="z. B. wer geprüft hat" /></Field>
      </div>
      <ErrorBox error={error} />
      <button className="secondary" disabled={busy || !doneOn} onClick={() => run(async () => { await api.post('/api/privacy/security-checks', { kind: c.kind, doneOn, note }); onSaved() })}>Datum eintragen</button>
    </fieldset>
  )
}

const decisionText = { Needed: 'nötig', NotNeeded: 'nicht nötig' } as const

function ReviewView({ id, version, onChange, onClose }: { id: string; version: number; onChange: () => void; onClose: () => void }) {
  const [review, error, reload] = useLoad(() => api.get<Review>(`${base}/${id}`), [id, version])
  const [backup, setBackup] = useState<{ testedOn: string; note: string } | null>(null)
  const [summary, setSummary] = useState('')
  const [run, actionError, busy] = useAction()
  if (!review) return <ErrorBox error={error} />
  const url = `${base}/${id}`
  const fixed = review.completed
  const act = (fn: () => Promise<unknown>) => run(async () => { await fn(); reload(); onChange() })
  const b = backup ?? { testedOn: review.backupTestedOn ?? '', note: review.backupNote ?? '' }
  return (
    <Card title={`Prüfung ${review.number}${fixed ? ' (abgeschlossen)' : ''}`} actions={<button className="secondary" onClick={onClose}>Schließen</button>}>
      <ErrorBox error={actionError} />
      {fixed && <p className="notice">Abgeschlossen am {date(review.completedOn!)} von {review.completedBy}. Diese Prüfung ist festgehalten und kann nicht mehr geändert werden.
        {' '}<button className="link" onClick={() => run(() => download(`${url}/review.pdf`, `Jahrespruefung-Datenschutz-${review.number}.pdf`))}>Als PDF speichern</button></p>}
      <h3>Checkliste</h3>
      {review.items.map(i => <fieldset key={i.key} className="card">
        <label className="check">
          <input type="checkbox" checked={i.done} disabled={fixed || busy} onChange={e => act(() => api.put(`${url}/items/${i.key}`, { done: e.target.checked, note: i.note }))} />
          <span><strong>{i.title}</strong><br />{i.question}</span>
        </label>
        {i.facts.map(f => <p key={f.text} className={f.attention ? 'warning' : 'muted'}>{f.text}</p>)}
        {i.link && !fixed && <Link className="tap" to={i.link}>Öffnen</Link>}
        {i.key === 'backup' && <>
          <div className="grid2">
            <Field label="Datum des Tests"><input type="date" disabled={fixed} value={b.testedOn} onChange={e => setBackup({ ...b, testedOn: e.target.value })} /></Field>
            <Field label="Notiz zum Ergebnis"><input maxLength={1000} disabled={fixed} value={b.note} onChange={e => setBackup({ ...b, note: e.target.value })} /></Field>
          </div>
          {!fixed && <button className="secondary" disabled={busy} onClick={() => act(async () => { await api.put(`${url}/backup-test`, { testedOn: b.testedOn || null, note: b.note }); setBackup(null) })}>Test speichern</button>}
        </>}
        {i.done && <p className="muted">Abgehakt {i.doneAt && dateTime(i.doneAt)} von {i.doneBy}</p>}
        {(!fixed || i.note) && i.key !== 'backup' && <Note item={i} disabled={fixed || busy} onSave={note => act(() => api.put(`${url}/items/${i.key}`, { done: i.done, note }))} />}
      </fieldset>)}

      <h3>Einschätzung mit Begründung</h3>
      <p className="muted">Die App entscheidet nichts. Bitte gib bei jeder Frage die Entscheidung und den Grund an.</p>
      {review.assessments.map(a => <Assessment key={a.id} a={a} fixed={fixed} busy={busy}
        onSave={(decision, reason) => act(() => api.put(`${url}/assessments`, { kind: a.kind, subject: a.subject, decision, reason }))}
        onDelete={a.kind === 'NewProcessing' ? () => act(() => api.del(`${url}/assessments/${a.id}`)) : undefined} />)}
      {!fixed && <>
        {review.suggestions.filter(s => !s.assessed).map(s => <p key={s.subject} className="choice">
          <span>Neue Verarbeitung: <strong>{s.subject}</strong><br /><span className="muted">{s.reason}</span></span>
          <button className="secondary" disabled={busy} onClick={() => act(() => api.put(`${url}/assessments`, { kind: 'NewProcessing', subject: s.subject, decision: null, reason: '' }))}>Einschätzen</button>
        </p>)}
        <NewProcessing busy={busy} onAdd={subject => act(() => api.put(`${url}/assessments`, { kind: 'NewProcessing', subject, decision: null, reason: '' }))} />
      </>}

      {fixed ? review.summary && <p><strong>Zusammenfassung:</strong> {review.summary}</p> : <>
        <h3>Abschluss</h3>
        {review.open.length > 0 ? <><p>Das fehlt noch:</p><ul>{review.open.map(o => <li key={o}>{o}</li>)}</ul></> : <p className="ok">Alles ist ausgefüllt.</p>}
        <Area label="Zusammenfassung (optional)" value={summary} onChange={setSummary} />
        <Confirm label="Prüfung abschließen" question="Nach dem Abschluss kann diese Prüfung nicht mehr geändert werden. Abschließen?" yes="Ja, abschließen" disabled={busy || review.open.length > 0}
          onYes={() => act(() => api.post(`${url}/complete`, { summary }))} />
        <Confirm label="Prüfung verwerfen" question="Der Entwurf wird gelöscht." yes="Ja, verwerfen" disabled={busy} onYes={() => run(async () => { await api.del(url); onClose() })} />
      </>}
    </Card>
  )
}

function Note({ item, disabled, onSave }: { item: Review['items'][number]; disabled: boolean; onSave: (note: string | null) => void }) {
  const [note, setNote] = useState(item.note ?? '')
  return (
    <Field label="Notiz (optional)">
      <input maxLength={1000} disabled={disabled} value={note} onChange={e => setNote(e.target.value)} onBlur={() => note !== (item.note ?? '') && onSave(note || null)} />
    </Field>
  )
}

function Assessment({ a, fixed, busy, onSave, onDelete }: { a: ReviewAssessment; fixed: boolean; busy: boolean; onSave: (d: string | null, r: string) => void; onDelete?: () => void }) {
  const [decision, setDecision] = useState<string>(a.decision ?? '')
  const [reason, setReason] = useState(a.reason)
  const dirty = decision !== (a.decision ?? '') || reason !== a.reason
  return (
    <fieldset className="card">
      <legend>{a.label}{a.subject && `: ${a.subject}`}</legend>
      {fixed ? <p><strong>{a.decision ? decisionText[a.decision] : 'offen'}</strong>. {a.reason}</p> : <>
        <Field label="Entscheidung">
          <select value={decision} onChange={e => setDecision(e.target.value)}>
            <option value="">noch nicht entschieden</option>
            <option value="Needed">nötig</option>
            <option value="NotNeeded">nicht nötig</option>
          </select>
        </Field>
        <Area label="Begründung" rows={3} value={reason} onChange={setReason} />
        <button className="secondary" disabled={busy || !dirty} onClick={() => onSave(decision || null, reason)}>Speichern</button>
        {onDelete && <button className="link" disabled={busy} onClick={onDelete}>Entfernen</button>}
      </>}
    </fieldset>
  )
}

function NewProcessing({ onAdd, busy }: { onAdd: (subject: string) => void; busy: boolean }) {
  const [subject, setSubject] = useState('')
  return (
    <div className="grid2">
      <Field label="Weitere neue Verarbeitung einschätzen"><input maxLength={120} value={subject} onChange={e => setSubject(e.target.value)} placeholder="z. B. Newsletter" /></Field>
      <div><button className="secondary" disabled={busy || !subject.trim()} onClick={() => { onAdd(subject.trim()); setSubject('') }}>Hinzufügen</button></div>
    </div>
  )
}
