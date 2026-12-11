import { useState } from 'react'
import { api, date, eur, today } from '../api'
import { ErrorBox, Field, useAction, useLoad } from '../ui'

type Account = { id: string; name: string; kind: string }
type Receipt = { id: string; originalFileName: string; receivedAt: string; amount: number | null; supplier: string | null; status: string }
type ClaimRef = { id: string; reference: string; amount: number; paidAmount: number }

/** "Zahlung erfassen": cash (booked into the cash box) or a bank payment without a bank line. */
export default function PaymentForm({ claim, onDone, onCancel }: { claim: ClaimRef; onDone: () => void; onCancel: () => void }) {
  const outstanding = claim.amount - claim.paidAmount
  const [accounts] = useLoad(() => api.get<Account[]>('/api/cash/accounts'))
  const [receipts] = useLoad(() => api.get<Receipt[]>('/api/receipts'))
  const boxes = (accounts ?? []).filter(a => a.kind === 'Cash')
  const [f, setF] = useState({ kind: 'Cash', date: today(), amount: outstanding.toFixed(2), note: '', accountId: '', receiptId: '' })
  const [run, error, busy] = useAction(onDone)
  const amount = +f.amount.replace(',', '.')
  const cash = f.kind === 'Cash'

  return (
    <div>
      <p className="muted">{claim.reference}: offen {eur(outstanding)}. Teilzahlungen sind möglich, die Forderung bleibt dann mit dem Rest offen.</p>
      <div className="grid2">
        <Field label="Art">
          <select value={f.kind} onChange={e => setF({ ...f, kind: e.target.value })}>
            <option value="Cash">Barzahlung (Kassa)</option>
            <option value="Bank">Überweisung ohne Kontoauszug</option>
          </select>
        </Field>
        <Field label="Zahlungsdatum"><input type="date" max={today()} value={f.date} onChange={e => setF({ ...f, date: e.target.value })} /></Field>
        <Field label="Betrag"><input inputMode="decimal" value={f.amount} onChange={e => setF({ ...f, amount: e.target.value })} /></Field>
        {cash && boxes.length > 1 && <Field label="Kassa">
          <select value={f.accountId} onChange={e => setF({ ...f, accountId: e.target.value })}>
            <option value="">Kassa wählen …</option>
            {boxes.map(a => <option key={a.id} value={a.id}>{a.name}</option>)}
          </select>
        </Field>}
        <Field label="Beleg (optional)">
          <select value={f.receiptId} onChange={e => setF({ ...f, receiptId: e.target.value })}>
            <option value="">– kein Beleg –</option>
            {(receipts ?? []).filter(r => r.status !== 'Rejected').map(r =>
              <option key={r.id} value={r.id}>{date(r.receivedAt)} {r.supplier ?? r.originalFileName}{r.amount != null ? ` ${eur(r.amount)}` : ''}</option>)}
          </select>
        </Field>
        <Field label="Notiz"><input value={f.note} maxLength={500} onChange={e => setF({ ...f, note: e.target.value })} placeholder={cash ? 'z. B. beim Clubabend bezahlt' : 'z. B. Überweisung vom Zweitkonto'} /></Field>
      </div>
      {cash && boxes.length === 0 && accounts && <p className="error">Es gibt keine Kassa. Bitte zuerst im Kassabuch eine Handkassa anlegen.</p>}
      {!cash && <p className="muted">Wird nur bei der Forderung vermerkt. Die Kontobuchung kommt mit dem nächsten Kontoauszug ins Kassabuch.</p>}
      <div className="row">
        <button disabled={busy || !(amount > 0) || amount > outstanding + 1e-9 || !f.date || (cash && (boxes.length === 0 || (boxes.length > 1 && !f.accountId)))}
          onClick={() => run(() => api.post(`/api/fees/claims/${claim.id}/payments`, {
            kind: f.kind, date: f.date, amount, note: f.note || null,
            accountId: cash && f.accountId ? f.accountId : null, receiptId: f.receiptId || null,
          }))}>Zahlung speichern</button>
        <button className="secondary" onClick={onCancel}>Abbrechen</button>
      </div>
      <ErrorBox error={error} />
    </div>
  )
}
