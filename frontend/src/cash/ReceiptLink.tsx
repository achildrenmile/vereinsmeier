import { useState } from 'react'
import { api, date, eur, openFile } from '../api'
import { ErrorBox, Field, useAction, useLoad } from '../ui'

export type Target = { cashEntryId: string | null; bankTransactionId: string | null; date: string; amount: number; category: string | null; counterparty: string | null; text: string; bankLine: string | null }
export type FreeReceipt = { id: string; status: string; date: string; amount: number | null; name: string }
type LinkInfo = { text: string | null; canUnlink: boolean }

const same = (a: number | null | undefined, b: number) => a != null && Math.abs(Math.abs(a) - Math.abs(b)) < 0.005

/** The receipts that do not belong to a booking yet; those with the right amount come first. */
export function ReceiptSelect({ value, onChange, amount, pending = false, label = 'Beleg (optional)' }: {
  value: string; onChange: (id: string) => void; amount?: number; pending?: boolean; label?: string
}) {
  const [list, error] = useLoad(() => api.get<FreeReceipt[]>(`/api/receipts/free?pending=${pending}`), [pending])
  const sorted = [...(list ?? [])].sort((a, b) => Number(same(b.amount, amount ?? NaN)) - Number(same(a.amount, amount ?? NaN)))
  return (
    <Field label={label}>
      <select value={value} onChange={e => onChange(e.target.value)}>
        <option value="">– kein Beleg –</option>
        {sorted.map(r => <option key={r.id} value={r.id}>{date(r.date)} {r.name}{r.amount != null && ` ${eur(r.amount)}`}{r.status === 'Pending' && ' (noch zu prüfen)'}</option>)}
      </select>
      <ErrorBox error={error} />
    </Field>
  )
}

export const targetKey = (t: Target) => t.cashEntryId ?? `bank:${t.bankTransactionId}`

/** What the API expects for a chosen booking. */
export const targetInput = (key: string) => key.startsWith('bank:') ? { cashEntryId: null, bankTransactionId: key.slice(5) } : { cashEntryId: key || null, bankTransactionId: null }

/** Bookings without a receipt; those with the amount of the receipt come first. */
export function TargetSelect({ value, onChange, targets, amount, label }: { value: string; onChange: (key: string) => void; targets: Target[]; amount: number | null; label: string }) {
  const fits = targets.filter(t => same(amount, t.amount))
  const others = targets.filter(t => !fits.includes(t))
  const option = (t: Target) => <option key={targetKey(t)} value={targetKey(t)}>{date(t.date)} {eur(t.amount)} {t.counterparty ?? ''} {t.text}</option>
  return (
    <Field label={label}>
      <select value={value} onChange={e => onChange(e.target.value)}>
        <option value="">keine Buchung</option>
        {fits.length > 0 && <optgroup label="Gleicher Betrag">{fits.map(option)}</optgroup>}
        {others.length > 0 && <optgroup label={fits.length > 0 ? 'Andere Buchungen' : 'Buchungen ohne Beleg'}>{others.map(option)}</optgroup>}
      </select>
    </Field>
  )
}

/** For a filed receipt: shows its booking, or links it to one (UC-R-03). */
export function ReceiptBooking({ receiptId, amount, onChanged }: { receiptId: string; amount: number | null; onChanged?: () => void }) {
  const [link, linkError, reload] = useLoad(() => api.get<LinkInfo>(`/api/receipts/${receiptId}/link`), [receiptId])
  const [targets, , reloadTargets] = useLoad(() => api.get<Target[]>('/api/receipts/targets'), [receiptId])
  const [target, setTarget] = useState('')
  const [run, error, busy] = useAction(() => { setTarget(''); reload(); reloadTargets(); onChanged?.() })
  if (!link) return <ErrorBox error={linkError} />
  return (
    <>
      <h3>Buchung</h3>
      {link.text ? <p>{link.text} {link.canUnlink && <button className="link" disabled={busy} onClick={() => run(() => api.post(`/api/receipts/${receiptId}/unlink`))}>Verknüpfung lösen</button>}</p> : <>
        <TargetSelect label="Gehört zu" value={target} onChange={setTarget} targets={targets ?? []} amount={amount} />
        <button className="secondary" disabled={busy || !target} onClick={() => run(() => api.post(`/api/receipts/${receiptId}/link`, targetInput(target)))}>Beleg verknüpfen</button>
      </>}
      <ErrorBox error={error} />
    </>
  )
}

/** Receipt of a cash book line: open it, remove the link, or choose one. */
export function EntryReceipt({ entry, closed, onDone }: { entry: { id: string; amount: number; receiptId: string | null }; closed: boolean; onDone: () => void }) {
  const [open, setOpen] = useState(false)
  const [receiptId, setReceiptId] = useState('')
  const [run, error, busy] = useAction(() => { setOpen(false); setReceiptId(''); onDone() })
  return (
    <div>
      {entry.receiptId ? <>
        <button className="link" onClick={() => run(() => openFile(`/api/receipts/${entry.receiptId}/file`))}>Beleg öffnen</button>
        {!closed && <button className="link" disabled={busy} onClick={() => run(() => api.post(`/api/receipts/${entry.receiptId}/unlink`))}>Verknüpfung lösen</button>}
      </> : !closed && <button className="link" aria-expanded={open} onClick={() => setOpen(!open)}>Beleg verknüpfen</button>}
      {open && !entry.receiptId && <>
        <ReceiptSelect label="Beleg" value={receiptId} onChange={setReceiptId} amount={entry.amount} />
        <button className="secondary" disabled={busy || !receiptId} onClick={() => run(() => api.post(`/api/receipts/${receiptId}/link`, { cashEntryId: entry.id, bankTransactionId: null }))}>Verknüpfen</button>
        <p className="muted">Zur Auswahl stehen geprüfte Belege, die noch zu keiner Buchung gehören.</p>
      </>}
      <ErrorBox error={error} />
    </div>
  )
}
