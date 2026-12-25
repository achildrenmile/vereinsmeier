import { useState } from 'react'
import { api, date, eur } from '../api'
import ReasonForm from '../components/ReasonForm'
import { Card, ErrorBox, Field, useAction } from '../ui'
import type { Claim, WriteOff } from './ClaimList'

export type ManualPayment = { id: string; claimId: string; paymentDate: string; amount: number }
export type WaitingCredit = { id: string; bookingDate: string; amount: number; counterpartyName: string | null; remittanceInfo: string | null; reason: string | null; category: string | null }
export type NoFeeLine = { id: string; bookingDate: string; amount: number; counterpartyName: string | null; remittanceInfo: string | null; category: string | null; reason: string | null; by: string | null; at: string | null }

/** Credits that wait for a person, and those marked as no fee (UC-F-02). */
export default function BankQueue({ credits, noFee, claims, writeOffs, payments, refOf, onDone }: {
  credits: WaitingCredit[]; noFee: NoFeeLine[]; claims: Claim[]; writeOffs: WriteOff[]; payments: ManualPayment[]; refOf: (claimId: string) => string; onDone: () => void
}) {
  const [note, setNote] = useState<string | null>(null)
  if (credits.length + noFee.length === 0 && !note) return null
  return (
    <Card title="Gutschriften ohne Zuordnung">
      {note && <p className="warning" role="status">{note}</p>}
      {credits.length === 0 ? <p className="muted">Alle Gutschriften sind erledigt.</p>
        : <table><tbody>{credits.map(t => <CreditRow key={t.id} t={t} claims={claims} writeOffs={writeOffs} payments={payments.filter(p => p.amount === t.amount)} refOf={refOf} onDone={n => { setNote(n); onDone() }} />)}</tbody></table>}
      {noFee.length > 0 && <details>
        <summary>Als „kein Beitrag“ markiert ({noFee.length})</summary>
        <ul className="plain">{noFee.map(l => <li key={l.id} className="choice">
          <div>{date(l.bookingDate)} {eur(l.amount)} {l.counterpartyName} <span className="muted">{l.remittanceInfo}</span>
            <div className="muted">{l.category}{l.reason && `: ${l.reason}`}{l.by && ` (${l.by}, ${date(l.at)})`}</div></div>
          <ReasonForm label="Zurücknehmen" confirm="Zurücknehmen" onSubmit={reason => api.post(`/api/fees/bank-transactions/${l.id}/no-fee/undo`, { reason })} onDone={onDone}>
            Die Gutschrift steht danach wieder in der Liste ohne Zuordnung.
          </ReasonForm>
        </li>)}</ul>
      </details>}
    </Card>
  )
}

/** Same idea as the matching on the server: only letters and digits count. */
const plain = (s: string) => s.toUpperCase().replace(/[^A-Z0-9]/g, '')

function CreditRow({ t, claims, writeOffs, payments, refOf, onDone }: {
  t: WaitingCredit; claims: Claim[]; writeOffs: WriteOff[]; payments: ManualPayment[]; refOf: (claimId: string) => string; onDone: (note: string | null) => void
}) {
  const [choice, setChoice] = useState('')
  const [overpaid, setOverpaid] = useState(false)
  const [noFee, setNoFee] = useState<{ category: string; reason: string } | null>(null)
  const [run, error, busy] = useAction()
  const late = writeOffs.find(w => plain(t.remittanceInfo ?? '').includes(plain(w.reference)))
  const claim = claims.find(c => c.id === choice)
  const off = writeOffs.find(w => 'w:' + w.claimId === choice)
  const rest = claim ? claim.amount - claim.paidAmount : off ? off.claimAmount - off.paidAmount : null
  const tooMuch = rest != null && t.amount > rest + 0.004
  const assign = () => run(async () => {
    const url = `/api/fees/bank-transactions/${t.id}`
    let note: string | null = null
    if (choice.startsWith('p:')) await api.post(`${url}/link-payment`, { paymentId: choice.slice(2) })
    else if (choice.startsWith('w:')) await api.post(`${url}/assign-written-off`, { claimId: choice.slice(2), overpaid })
    else note = (await api.post<{ note: string | null }>(`${url}/assign`, { claimId: choice, overpaid })).note
    onDone(note)
  })
  const actions = noFee ? <form onSubmit={e => { e.preventDefault(); void run(async () => { await api.post(`/api/fees/bank-transactions/${t.id}/no-fee`, noFee); onDone(null) }) }}>
    <Field label="Was ist es? (Kategorie im Kassabuch)"><input required autoFocus maxLength={100} placeholder="z. B. Spenden" value={noFee.category} onChange={e => setNoFee({ ...noFee, category: e.target.value })} /></Field>
    <Field label="Anmerkung (freiwillig)"><input maxLength={500} value={noFee.reason} onChange={e => setNoFee({ ...noFee, reason: e.target.value })} /></Field>
    <div className="row">
      <button disabled={busy || !noFee.category.trim()}>Als „kein Beitrag“ speichern</button>
      <button type="button" className="link" onClick={() => setNoFee(null)}>Abbrechen</button>
    </div>
    <ErrorBox error={error} />
  </form> : <>
    <select aria-label="Beitrag" value={choice} onChange={e => { setChoice(e.target.value); setOverpaid(false) }}><option value="">Beitrag wählen …</option>
      {claims.map(c => <option key={c.id} value={c.id}>{c.reference} ({eur(c.amount - c.paidAmount)})</option>)}
      {payments.length > 0 && <optgroup label="Bereits erfasste Überweisung">
        {payments.map(p => <option key={p.id} value={'p:' + p.id}>{refOf(p.claimId) || 'Beitrag'} vom {date(p.paymentDate)} ({eur(p.amount)})</option>)}
      </optgroup>}
      {writeOffs.length > 0 && <optgroup label="Abgeschriebener Beitrag">
        {writeOffs.map(w => <option key={w.claimId} value={'w:' + w.claimId}>{w.reference} {w.name} (abgeschrieben {eur(w.amount)})</option>)}
      </optgroup>}</select>
    {tooMuch && <label className="check"><input type="checkbox" checked={overpaid} onChange={e => setOverpaid(e.target.checked)} />Es sind nur {eur(rest)} offen. Die ganze Gutschrift gehört trotzdem zu diesem Beitrag.</label>}
    <button className="secondary" disabled={!choice || busy || (tooMuch && !overpaid)} onClick={assign}>Zuordnen</button>
    <button className="link" onClick={() => setNoFee({ category: t.category ?? '', reason: '' })}>Kein Beitrag</button>
    <ErrorBox error={error} />
  </>
  // On a phone the choice gets a line of its own below the credit.
  return <>
    <tr>
      <td><span className="hide-sm">{date(t.bookingDate)}</span><span className="only-sm">{eur(t.amount)}<br /><span className="muted">{date(t.bookingDate)}</span></span></td>
      <td className="hide-sm">{eur(t.amount)}</td><td className="wrap">{t.counterpartyName}<br /><span className="muted">{t.remittanceInfo}</span>
        {late ? <p className="warning">Der Beitrag {late.reference} ({late.name}) wurde am {date(late.at)} abgeschrieben. Bitte entscheiden, wohin die Zahlung gehört.</p>
          : t.reason && <p className="warning">{t.reason}</p>}</td>
      <td className="wrap hide-sm">{actions}</td>
    </tr>
    <tr className="only-sm"><td colSpan={2} className="wrap">{actions}</td></tr>
  </>
}
