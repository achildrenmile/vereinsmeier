import { Link } from 'react-router-dom'
import { api, date, eur } from '../api'
import { Badge, Card, ErrorBox, useAction, useLoad } from '../ui'

export type Approval = {
  entryId: string; date: string; amount: number; counterparty: string | null; text: string; state: 'Approval' | 'Review' | 'Void' | 'Done'
  enteredBy: string; enteredAs: string | null; approvals: { function: string; by: string; at: string }[]; missing: string | null; canApprove: boolean; canState: boolean; categoryChanged: boolean; voidReason: string | null
}

/** With a notice the signed-in person cannot approve anything: it says what is missing. */
export type Approvals = { notice: string | null; items: Approval[] }

const when = (s: string) => new Date(s).toLocaleString('de-AT', { dateStyle: 'medium', timeStyle: 'short' })

/** Who approved an expense above the limit, whose approval is missing, and the button for those who may approve (UC-K-02). */
export function ApprovalInfo({ a, onDone }: { a: Approval; onDone: () => void }) {
  const [run, error, busy] = useAction(onDone)
  const review = a.state === 'Review'
  const voiding = a.state === 'Void'
  return (
    <div>
      {a.state !== 'Done' && <Badge tone="warn">{voiding ? 'Storno wartet auf Freigabe' : review ? 'nachträglich zu prüfen' : 'wartet auf Freigabe'}</Badge>}
      {voiding && <div className="muted">Grund für den Storno: {a.voidReason}</div>}
      {a.categoryChanged ? <div className="muted">Kategorie geändert: {a.enteredAs} {a.enteredBy}</div>
        : a.enteredAs && <div className="muted">{voiding ? 'Storno beantragt' : 'erfasst'}: {a.enteredAs} {a.enteredBy}</div>}
      {a.approvals.map(p => <div key={p.by} className="muted">{a.state === 'Review' ? 'bestätigt' : 'freigegeben'}: {p.function} {p.by}, {when(p.at)}</div>)}
      {a.missing && <div>Es fehlt noch: {a.missing}.</div>}
      {a.canApprove && <button className="secondary" disabled={busy} onClick={() => run(() => api.post(`/api/cash/entries/${a.entryId}/approve`))}>{voiding ? 'Storno freigeben' : review ? 'Geprüft' : 'Freigeben'}</button>}
      {voiding && <button className="link" disabled={busy} onClick={() => run(() => api.post(`/api/cash/entries/${a.entryId}/void/withdraw`))}>Storno-Antrag zurückziehen</button>}
      {a.canState && <>
        <div className="muted">{a.categoryChanged ? 'Du hast die Kategorie geändert' : 'Du hast diese Ausgabe erfasst'}, und deine Funktion ist dazu nicht gespeichert.</div>
        <button className="secondary" disabled={busy} onClick={() => run(() => api.post(`/api/cash/entries/${a.entryId}/state-function`))}>Meine Funktion nachtragen</button>
      </>}
      <ErrorBox error={error} />
    </div>
  )
}

/** Everything that waits, over all years. */
export function OpenApprovals({ list, notice, onDone }: { list: Approval[]; notice: string | null; onDone: () => void }) {
  if (list.length === 0) return null
  return (
    <Card title={`Offene Freigaben (${list.length})`}>
      <p className="muted">Ausgaben über der Freigabegrenze gibt das Präsidium frei; bei jeder steht, wessen Freigabe noch fehlt. Wer die Ausgabe erfasst hat, zählt mit, gibt sie aber nicht selbst frei. Wird aus einer Ausgabe eine Umbuchung oder umgekehrt, beginnt die Freigabe von vorne. Abbuchungen aus dem Kontoauszug sind schon gebucht und werden nachträglich geprüft.</p>
      {notice && <p className="warning">{notice}</p>}
      <ul className="plain">{list.map(a => <li key={a.entryId} className="choice">
        <div><b>{eur(a.amount)}</b> {date(a.date)} <span className="muted">{a.counterparty} {a.text}</span></div>
        <ApprovalInfo a={a} onDone={onDone} />
      </li>)}</ul>
    </Card>
  )
}

/** Dashboard tile. */
export function ApprovalTile({ praesidium }: { praesidium: boolean }) {
  const [data, error] = useLoad(() => api.get<Approvals>('/api/cash/approvals'))
  const list = data?.items
  const review = list?.filter(a => a.state === 'Review').length ?? 0
  const mine = list?.filter(a => a.canApprove).length ?? 0
  return (
    <Card title="Offene Freigaben">
      <p className="big">{list?.length ?? '–'}</p>
      {review > 0 && <p className="muted">davon {review} nachträglich zu prüfen</p>}
      {mine > 0 && <p>{mine} {mine === 1 ? 'wartet' : 'warten'} auf dich</p>}
      {praesidium && data?.notice && list != null && list.length > 0 && <p className="warning">{data.notice}</p>}
      {list != null && list.length > 0 && <Link className="tap" to="/kassa">Zum Kassabuch</Link>}
      <ErrorBox error={error} />
    </Card>
  )
}
