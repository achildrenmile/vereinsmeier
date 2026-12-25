import { useState } from 'react'
import { Link, useNavigate, useParams } from 'react-router-dom'
import { api, date, download, today } from '../api'
import type { Member } from '../pages/Members'
import { Badge, Card, ErrorBox, Field, useAction, useLoad } from '../ui'
import { kindHint, kindText, outcomeText, type DataRequest, type ErasurePreview, type Outcome, type RequestKind } from './model'
import { Area, Confirm, CopyText } from './shared'

function Due({ r }: { r: DataRequest }) {
  if (r.answeredOn) return <Badge tone={r.overdue ? 'warn' : 'ok'}>{r.outcome && outcomeText[r.outcome]}{r.overdue ? ', verspätet' : ''}</Badge>
  if (r.overdue) return <Badge tone="bad">Frist abgelaufen</Badge>
  return <Badge tone={r.daysLeft <= 7 ? 'warn' : 'neutral'}>{r.daysLeft === 0 ? 'heute fällig' : r.daysLeft === 1 ? 'noch 1 Tag' : `noch ${r.daysLeft} Tage`}</Badge>
}

/** Data subject requests (UC-P-03). */
export default function RequestsTab() {
  const [list, error] = useLoad(() => api.get<DataRequest[]>('/api/privacy/requests'))
  const [adding, setAdding] = useState(false)
  const nav = useNavigate()
  return (
    <Card title="Anfragen von Betroffenen" actions={!adding && <button onClick={() => setAdding(true)}>Anfrage erfassen</button>}>
      <p>Wer Auskunft, Löschung oder ein anderes Recht verlangt, bekommt innerhalb eines Monats eine Antwort. Das gilt auch für Personen, die kein Mitglied sind.</p>
      {adding && <RequestForm onCancel={() => setAdding(false)} onSave={async f => { const r = await api.post<DataRequest>('/api/privacy/requests', f); nav(`/datenschutz/anfragen/${r.id}`) }} />}
      <ErrorBox error={error} />
      {list?.length === 0 && <p className="muted">Keine Anfragen.</p>}
      {list?.map(r => <div key={r.id} className="choice">
        <div><Link to={`/datenschutz/anfragen/${r.id}`}>{kindText[r.kind]}: {r.name}</Link>
          <div className="muted">Eingang {date(r.receivedOn)}, {r.answeredOn ? `beantwortet ${date(r.answeredOn)}` : `Frist ${date(r.dueOn)}`}</div></div>
        <Due r={r} />
      </div>)}
    </Card>
  )
}

type Form = { kind: RequestKind; receivedOn: string; memberId: string | null; name: string; email: string | null; note: string | null }

function RequestForm({ initial, onSave, onCancel }: { initial?: DataRequest; onSave: (f: Form) => Promise<void>; onCancel: () => void }) {
  const [f, setF] = useState<Form>(initial
    ? { kind: initial.kind, receivedOn: initial.receivedOn, memberId: initial.memberId, name: initial.name, email: initial.email, note: initial.note }
    : { kind: 'Access', receivedOn: today(), memberId: null, name: '', email: null, note: null })
  const [members] = useLoad(() => api.get<Member[]>('/api/members'))
  const [run, error, busy] = useAction()
  const pick = (id: string) => {
    const m = members?.find(x => x.id === id)
    setF({ ...f, memberId: id || null, ...(m && { name: `${m.firstName} ${m.lastName}`, email: m.email || null }) })
  }
  return (
    <form className="panel" onSubmit={e => { e.preventDefault(); run(() => onSave(f)) }}>
      <div className="grid2">
        <Field label="Art der Anfrage"><select value={f.kind} onChange={e => setF({ ...f, kind: e.target.value as RequestKind })}>
          {Object.entries(kindText).map(([k, t]) => <option key={k} value={k}>{t}</option>)}</select></Field>
        <Field label="Eingegangen am"><input type="date" required max={today()} value={f.receivedOn} onChange={e => setF({ ...f, receivedOn: e.target.value })} /></Field>
      </div>
      <Field label="Mitglied"><select value={f.memberId ?? ''} onChange={e => pick(e.target.value)}>
        <option value="">kein Mitglied</option>{(members ?? []).map(m => <option key={m.id} value={m.id}>{m.number ? `${m.number} ` : ''}{m.firstName} {m.lastName}</option>)}</select></Field>
      <div className="grid2">
        <Field label="Name"><input required value={f.name} onChange={e => setF({ ...f, name: e.target.value })} /></Field>
        <Field label="E-Mail"><input type="email" value={f.email ?? ''} onChange={e => setF({ ...f, email: e.target.value || null })} /></Field>
      </div>
      <Area label="Worum geht es? (nur das Nötigste)" value={f.note ?? ''} onChange={note => setF({ ...f, note: note || null })} />
      <ErrorBox error={error} />
      <button disabled={busy}>Speichern</button>
      <button type="button" className="secondary" onClick={onCancel}>Abbrechen</button>
    </form>
  )
}

export function RequestDetail() {
  const { id } = useParams()
  const url = `/api/privacy/requests/${id}`
  const [r, error, reload] = useLoad(() => api.get<DataRequest>(url), [url])
  const [editing, setEditing] = useState(false)
  const [method, setMethod] = useState('')
  const [info, setInfo] = useState('')
  const [run, actionError, busy] = useAction(reload)
  if (!r) return <><ErrorBox error={error} /><p><Link to="/datenschutz/anfragen">Zurück zu den Anfragen</Link></p></>
  const open = !r.answeredOn
  const checked = r.identityCheckedOn != null

  return (
    <>
      <p><Link to="/datenschutz/anfragen">Zurück zu den Anfragen</Link></p>
      <Card title={`${kindText[r.kind]}: ${r.name}`} actions={<Due r={r} />}>
        {editing ? <RequestForm initial={r} onCancel={() => setEditing(false)} onSave={async f => { await api.put(url, f); setEditing(false); reload() }} /> : <>
          <dl className="facts">
            <dt>Eingang</dt><dd>{date(r.receivedOn)}</dd>
            <dt>Frist</dt><dd>{date(r.dueOn)}{r.dueOnNonWorkingDay && <span className="muted"> ({r.dueOnNonWorkingDay}; antworte am besten vorher)</span>}</dd>
            <dt>Person</dt><dd>{r.name}{r.email && `, ${r.email}`}{r.memberId ? ' (Mitglied)' : r.erasedAt ? '' : ' (kein Mitglied)'}</dd>
            {r.note && <><dt>Inhalt</dt><dd>{r.note}</dd></>}
            {r.extensionMonths > 0 && <><dt>Verlängerung</dt><dd>{r.extensionMonths === 1 ? '1 Monat' : `${r.extensionMonths} Monate`}, Person informiert am {date(r.extensionNoticeOn)}, eingetragen am {date(r.extendedOn)}. {r.extensionReason}</dd></>}
            {r.erasedAt && <><dt>Gelöscht</dt><dd>{date(r.erasedAt)}, {r.erasedBy}</dd></>}
          </dl>
          {open && !r.erasedAt && <button className="secondary" onClick={() => setEditing(true)}>Bearbeiten</button>}
        </>}
        <ErrorBox error={actionError} />
      </Card>
      <Card title="1. Identität">
        {checked ? <p>Geprüft am {date(r.identityCheckedOn)} von {r.identityCheckedBy}: {r.identityMethod}</p>
          : open ? <form onSubmit={e => { e.preventDefault(); run(() => api.post(`${url}/identity`, { method })) }}>
            <p>Prüf zuerst, ob die Anfrage wirklich von dieser Person kommt. Verlang nur dann einen Ausweis, wenn du Zweifel hast, und speichere keine Kopie.</p>
            <Field label="Wie hast du geprüft?"><input required placeholder="z. B. Antwort an die gespeicherte E-Mail-Adresse" value={method} onChange={e => setMethod(e.target.value)} /></Field>
            <button disabled={busy}>Identität bestätigt</button>
          </form> : <p className="muted">Nicht geprüft.</p>}
      </Card>
      {open && <Card title="2. Bearbeiten">
        <p>{kindHint[r.kind]}</p>
        {!checked && <p className="muted">Möglich nach der Prüfung der Identität.</p>}
        {checked && (r.kind === 'Access' || r.kind === 'Portability') &&
          <Export url={url} />}
        {checked && r.kind === 'Rectification' && r.memberId && <p><Link className="tap" to={`/mitglieder?mitglied=${r.memberId}&korrektur=1`}>Daten beim Mitglied korrigieren</Link></p>}
        {checked && r.kind === 'ConsentWithdrawal' && r.memberId && <Confirm label="Foto-Einwilligung widerrufen" yes="Ja, widerrufen" disabled={busy}
          question="Die Foto-Einwilligung dieses Mitglieds jetzt widerrufen?" onYes={() => run(async () => { await api.post(`${url}/withdraw-photo-consent`); setInfo('Die Einwilligung ist widerrufen.') })} />}
        {checked && r.kind === 'ConsentWithdrawal' && r.memberId && <Confirm label="Einwilligung zu Werbung widerrufen" yes="Ja, widerrufen" disabled={busy}
          question="Die Einwilligung dieses Mitglieds zu Werbung per E-Mail jetzt widerrufen?" onYes={() => run(async () => { await api.post(`${url}/stop-mails`); setInfo('Die Einwilligung ist widerrufen.') })} />}
        {checked && r.kind === 'Objection' && r.memberId && <Confirm label="Rundschreiben abstellen" yes="Ja, abstellen" disabled={busy}
          question="Diesem Mitglied keine Vereinsinformationen und keine Werbung mehr schicken? Einladungen zur Generalversammlung und Vorschreibungen gehen weiter hinaus." onYes={() => run(async () => { await api.post(`${url}/stop-mails`); setInfo('Das Mitglied bekommt keine Rundschreiben mehr.') })} />}
        {info && <p className="ok" role="status">{info}</p>}
        {checked && r.kind === 'Erasure' && !r.erasedAt && <Erasure url={url} onDone={reload} />}
        {r.canExtend && <Extension r={r} url={url} onDone={reload} />}
      </Card>}
      <Card title="3. Antwort">
        {open ? <Answer key={r.answer} r={r} url={url} onDone={reload} /> : <>
          <p>{r.outcome && outcomeText[r.outcome]} am {date(r.answeredOn)}, eingetragen von {r.answeredBy}</p>
          <pre className="preview">{r.answer}</pre>
          <p className="muted">Diese Anfrage wird ab {date(r.deletedFrom)} automatisch gelöscht.</p>
        </>}
      </Card>
    </>
  )
}

function Export({ url }: { url: string }) {
  const [h, error] = useLoad(() => api.get<HintLists & { taskTexts: boolean }>(`${url}/hints`), [url])
  const [run, actionError, busy] = useAction()
  return <>
    {h && <Hints h={h} />}
    {h?.taskTexts && <div className="notice"><p>Die Datei enthält Texte aus Aufgaben. Namen anderer Personen, die die App kennt, sind darin ersetzt. Bitte lies die Texte vor dem Weitergeben: Andere Namen erkennt die App nicht.</p></div>}
    <ErrorBox error={error ?? actionError} />
    <button className="secondary" disabled={busy} onClick={() => run(() => download(`${url}/export`, 'datenauskunft.json'))}>Daten herunterladen (JSON)</button>
  </>
}

type HintLists = Pick<ErasurePreview, 'others' | 'unclear'>

/** Records that are not part of the request, because the app cannot tell whose they are. */
const Hints = ({ h }: { h: HintLists }) => <>
  {h.others.length > 0 && <div className="notice"><p>Dieselbe E-Mail-Adresse, aber ein anderer Name. Diese Daten gehören nicht zur Anfrage: {h.others.join(', ')}</p></div>}
  {h.unclear.length > 0 && <div className="notice"><p>Bitte prüfe diese Einträge unter „Übernahme“ oder „Aufgaben“. Die App kann nicht entscheiden, ob sie zu dieser Person gehören:</p>
    <ul>{h.unclear.map(x => <li key={x}>{x}</li>)}</ul></div>}
</>

function Extension({ r, url, onDone }: { r: DataRequest; url: string; onDone: () => void }) {
  const lastNotice = today() < r.firstDueOn ? today() : r.firstDueOn
  const [f, setF] = useState({ months: 2, reason: '', noticeOn: today() <= r.firstDueOn ? today() : '' })
  const [run, error, busy] = useAction(onDone)
  return (
    <details className="entry">
      <summary>Frist verlängern</summary>
      <p>Nur bei komplexen oder vielen Anfragen. Informier zuerst die Person und nenn ihr den Grund, spätestens am {date(r.firstDueOn)}. Eintragen kannst du die Verlängerung auch später.</p>
      <form onSubmit={e => { e.preventDefault(); run(() => api.post(`${url}/extension`, f)) }}>
        <div className="grid2">
          <Field label="Verlängerung"><select value={f.months} onChange={e => setF({ ...f, months: +e.target.value })}><option value={1}>1 Monat</option><option value={2}>2 Monate</option></select></Field>
          <Field label="Person informiert am"><input type="date" required min={r.receivedOn} max={lastNotice} value={f.noticeOn} onChange={e => setF({ ...f, noticeOn: e.target.value })} /></Field>
        </div>
        <Area label="Grund" value={f.reason} onChange={reason => setF({ ...f, reason })} />
        <ErrorBox error={error} />
        <button disabled={busy || !f.reason.trim()}>Verlängerung eintragen</button>
      </form>
    </details>
  )
}

function Erasure({ url, onDone }: { url: string; onDone: () => void }) {
  const [p, error] = useLoad(() => api.get<ErasurePreview>(`${url}/erasure`), [url])
  const [member, setMember] = useState(false)
  const [auditor, setAuditor] = useState(false)
  const [takeover, setTakeover] = useState(false)
  const [ids, setIds] = useState<string[]>([])
  const [run, actionError, busy] = useAction(onDone)
  if (!p) return <ErrorBox error={error} />
  const none = !p.member && !p.auditor && !p.takeover && p.applications.length === 0
  return (
    <>
      <h3>Was soll gelöscht werden?</h3>
      {none && <p>Zu dieser Person gibt es keinen Mitgliedseintrag, keinen Antrag, keine Funktionsperiode als Rechnungsprüfer/in und keine Angaben in der Übernahme.</p>}
      {p.member && <Choice e={p.member} checked={member} onChange={setMember} />}
      {p.auditor && <Choice e={p.auditor} checked={auditor} onChange={setAuditor} />}
      {p.takeover && <Choice e={p.takeover} checked={takeover} onChange={setTakeover} />}
      {p.applications.map(a => <Choice key={a.id} e={a} checked={ids.includes(a.id)} onChange={on => setIds(on ? [...ids, a.id] : ids.filter(x => x !== a.id))} />)}
      {p.removed.length > 0 && <><h3>Das wird entfernt</h3><ul>{p.removed.map(x => <li key={x}>{x}</li>)}</ul></>}
      <h3>Das bleibt</h3>
      <ul>{p.stays.map(s => <li key={s.what}><strong>{s.what}</strong>{s.until && ` bis ${date(s.until)}`}: {s.reason}</li>)}</ul>
      <h3>Von Hand zu erledigen</h3>
      <ul>{p.manual.map(x => <li key={x}>{x}</li>)}</ul>
      <Hints h={p} />
      {!none && <Confirm label="Ausgewählte Daten löschen" yes="Ja, endgültig löschen" disabled={busy || (!member && !auditor && !takeover && ids.length === 0)}
        question="Das lässt sich nicht rückgängig machen. Wirklich löschen?" onYes={() => run(() => api.post(`${url}/erasure`, { member, auditor, takeover, applicationIds: ids }))} />}
      {![p.member, p.auditor, p.takeover, ...p.applications].some(e => e && !e.blocker) && <CopyText label="Vorschlag für die Antwort" text={p.answerText} />}
      <ErrorBox error={actionError} />
    </>
  )
}

const Choice = ({ e, checked, onChange }: { e: ErasurePreview['applications'][number]; checked: boolean; onChange: (on: boolean) => void }) => (
  <label className="check"><input type="checkbox" checked={checked} disabled={e.blocker != null} onChange={x => onChange(x.target.checked)} />
    <span>{e.text}: {e.name}{e.blocker && <span className="muted"><br />Derzeit nicht möglich: {e.blocker}</span>}</span></label>
)

function Answer({ r, url, onDone }: { r: DataRequest; url: string; onDone: () => void }) {
  const [f, setF] = useState<{ answeredOn: string; outcome: Outcome; answer: string }>({ answeredOn: today(), outcome: r.erasedAt ? 'PartlyFulfilled' : 'Fulfilled', answer: r.answer ?? '' })
  const [run, error, busy] = useAction(onDone)
  return (
    <form onSubmit={e => { e.preventDefault(); run(() => api.post(`${url}/answer`, f)) }}>
      <p>Schick die Antwort selbst an die Person und trag sie danach hier ein. Die App verschickt sie nicht.</p>
      <div className="grid2">
        <Field label="Beantwortet am"><input type="date" required min={r.receivedOn} max={today()} value={f.answeredOn} onChange={e => setF({ ...f, answeredOn: e.target.value })} /></Field>
        <Field label="Ergebnis"><select value={f.outcome} onChange={e => setF({ ...f, outcome: e.target.value as Outcome })}>
          {Object.entries(outcomeText).map(([k, t]) => <option key={k} value={k}>{t}</option>)}</select></Field>
      </div>
      <Area rows={8} label={f.outcome === 'Fulfilled' ? 'Antwort' : 'Antwort mit Begründung'} value={f.answer} onChange={answer => setF({ ...f, answer })} />
      {f.outcome !== 'Fulfilled' && <p className="muted">Nenn auch den Grund und weise auf die Beschwerde bei der Österreichischen Datenschutzbehörde und den gerichtlichen Rechtsbehelf hin.</p>}
      <ErrorBox error={error} />
      <button disabled={busy || !f.answer.trim()}>Antwort eintragen und abschließen</button>
    </form>
  )
}
