import { api, date, eur } from '../api'
import ReasonForm from '../components/ReasonForm'
import { ErrorBox, useLoad } from '../ui'

type Line = { kind: 'BankLine' | 'Recorded'; id: string; date: string; amount: number; text: string; note: string | null; voided: boolean; canUndo: boolean }

/** What was paid for a claim, with the way back for mistakes (UC-F-02, UC-F-04). */
export default function ClaimPayments({ claimId, onChanged, onClose }: { claimId: string; onChanged: () => void; onClose: () => void }) {
  const [data, error, reload] = useLoad(() => api.get<{ payments: Line[]; corrections: string[] }>(`/api/fees/claims/${claimId}/payment-history`), [claimId])
  const done = () => { reload(); onChanged() }
  return (
    <div>
      {data?.payments.length === 0 && <p className="muted">Für diesen Beitrag gibt es keine Zahlung.</p>}
      <ul className="plain">{data?.payments.map(p => <li key={p.id} className="choice">
        <div>{p.voided ? <s>{date(p.date)} {eur(p.amount)}</s> : <>{date(p.date)} <b>{eur(p.amount)}</b></>} <span className="muted">{p.text}</span>
          {p.note && <div className="muted">{p.note}</div>}</div>
        {p.canUndo && (p.kind === 'BankLine'
          ? <ReasonForm label="Zuordnung aufheben" confirm="Zuordnung aufheben" onSubmit={reason => api.post(`/api/fees/bank-transactions/${p.id}/unassign`, { reason })} onDone={done}>
              Die Gutschrift steht danach wieder bei „Gutschriften ohne Zuordnung“. Fehlt dann Geld, ist der Beitrag wieder offen, und es gehen wieder Erinnerungen hinaus.
            </ReasonForm>
          : <ReasonForm label="Stornieren" confirm="Zahlung stornieren" onSubmit={reason => api.post(`/api/fees/payments/${p.id}/void`, { reason })} onDone={done}>
              Die Zahlung bleibt mit deiner Begründung sichtbar, zählt aber nicht mehr. Der Beitrag ist dann wieder offen. Eine Barzahlung wird auch im Kassabuch storniert; liegt sie über der Freigabegrenze, muss das Präsidium zustimmen.
            </ReasonForm>)}
      </li>)}</ul>
      {data?.corrections.map(c => <p key={c} className="muted">{c}</p>)}
      <ErrorBox error={error} />
      <button className="link" onClick={onClose}>Schließen</button>
    </div>
  )
}
