import { useEffect, useState, type ReactNode } from 'react'
import { api, date, eur, openFile, today } from '../api'
import { userManager } from '../auth'
import { Badge, Card, ErrorBox, Field, useAction, useLoad } from '../ui'

/** Marks a suggestion that text recognition read from the file; the Kassier checks it against the receipt. */
const Recognized = ({ on }: { on: boolean }) => (on ? <span className="recognized" title="Aus dem Beleg gelesen, bitte prüfen">(erkannt)</span> : null)
/** Like Field, with the "erkannt" marker in the label. */
const SuggestionField = ({ label, ocr, children }: { label: string; ocr: boolean; children: ReactNode }) => (
  <label className="field"><span>{label}<Recognized on={ocr} /></span>{children}</label>
)

type Receipt = { id: string; originalFileName: string; contentType: string; source: string; sender: string | null; note: string | null; receivedAt: string; status: string; suggestedDate: string | null; suggestedAmount: number | null; suggestedSupplier: string | null; suggestedBankTransactionId: string | null; suggestedDateByOcr: boolean; suggestedAmountByOcr: boolean; suggestedSupplierByOcr: boolean; date: string | null; amount: number | null; supplier: string | null; category: string | null; filedName: string | null }

export default function Receipts() {
  const [status, setStatus] = useState('Pending')
  const [list, error, reload] = useLoad(() => api.get<Receipt[]>(`/api/receipts${status ? `?status=${status}` : ''}`), [status])
  const [mailbox] = useLoad(() => api.get<{ address: string | null }>('/api/receipts/mailbox'))
  const [note, setNote] = useState('')
  const [open, setOpen] = useState<Receipt | null>(null)
  const [run, actionError, busy] = useAction(reload)

  return (
    <>
      <Card title="Beleg erfassen">
        <p className="muted">Am Handy: Foto machen und per E-Mail an das Belege-Postfach schicken{mailbox?.address ? <> (<strong>{mailbox.address}</strong>)</> : null}. Schreibe Lieferant und Betrag in den Betreff, z. B. „Baumarkt 12,90“.{mailbox && !mailbox.address && ' Das Belege-Postfach ist nicht eingerichtet.'} Oder lade den Beleg hier hoch:</p>
        <Field label="Notiz (Lieferant Betrag)"><input value={note} onChange={e => setNote(e.target.value)} placeholder="Baumarkt 12,90" /></Field>
        <input type="file" accept="image/*,application/pdf" capture="environment" disabled={busy} onChange={e => {
          const file = e.target.files?.[0]
          if (!file) return
          const fd = new FormData(); fd.append('file', file)
          run(async () => { await api.post(`/api/receipts?note=${encodeURIComponent(note)}`, fd); setNote('') })
          e.target.value = ''
        }} />
        <ErrorBox error={actionError} />
      </Card>
      <Card title="Belege" actions={<select value={status} onChange={e => setStatus(e.target.value)}>
        <option value="Pending">zu prüfen</option><option value="Confirmed">abgelegt</option><option value="Rejected">verworfen</option><option value="">alle</option></select>}>
        <ErrorBox error={error} />
        <table><tbody>{(list ?? []).map(r => (
          <tr key={r.id} className="clickable" onClick={() => setOpen(r)}>
            <td>{date(r.receivedAt)}</td>
            <td>{r.filedName ?? r.note ?? r.originalFileName}<br /><span className="muted">{r.sender}</span></td>
            <td>{eur(r.amount ?? r.suggestedAmount)}</td>
            <td><Badge tone={r.status === 'Confirmed' ? 'ok' : r.status === 'Rejected' ? 'neutral' : 'warn'}>{{ Pending: 'zu prüfen', Confirmed: 'abgelegt', Rejected: 'verworfen' }[r.status]}</Badge></td>
          </tr>))}</tbody></table>
      </Card>
      {open && <ReceiptDetail key={open.id} r={open} onDone={() => { setOpen(null); reload() }} />}
    </>
  )
}

function ReceiptDetail({ r, onDone }: { r: Receipt; onDone: () => void }) {
  const [img, setImg] = useState<string | null>(null)
  const [f, setF] = useState({ date: r.suggestedDate ?? today(), amount: r.suggestedAmount ?? 0, supplier: r.suggestedSupplier ?? '', category: '' })
  const [run, error, busy] = useAction(onDone)

  useEffect(() => {
    if (!r.contentType.startsWith('image/') || r.contentType.includes('heic')) return
    let url: string | null = null
    userManager().getUser().then(u => fetch(`/api/receipts/${r.id}/file`, { headers: u ? { Authorization: `Bearer ${u.access_token}` } : {} }))
      .then(res => res.blob()).then(b => { url = URL.createObjectURL(b); setImg(url) })
    return () => { if (url) URL.revokeObjectURL(url) }
  }, [r])

  return (
    <Card title="Beleg prüfen" actions={<button className="link" onClick={onDone}>Schließen</button>}>
      {img ? <img className="receipt" src={img} alt="Beleg" /> : <button className="link" onClick={() => openFile(`/api/receipts/${r.id}/file`)}>Datei öffnen</button>}
      {r.status === 'Pending' ? <>
        <div className="grid2">
          <SuggestionField label="Belegdatum" ocr={r.suggestedDateByOcr}><input type="date" value={f.date} onChange={e => setF({ ...f, date: e.target.value })} /></SuggestionField>
          <SuggestionField label="Betrag" ocr={r.suggestedAmountByOcr}><input type="number" step="0.01" value={f.amount} onChange={e => setF({ ...f, amount: +e.target.value })} /></SuggestionField>
          <SuggestionField label="Lieferant" ocr={r.suggestedSupplierByOcr}><input value={f.supplier} onChange={e => setF({ ...f, supplier: e.target.value })} /></SuggestionField>
          <Field label="Kategorie"><input value={f.category} onChange={e => setF({ ...f, category: e.target.value })} placeholder="Material" /></Field>
        </div>
        {(r.suggestedDateByOcr || r.suggestedAmountByOcr || r.suggestedSupplierByOcr) &&
          <p className="muted">„erkannt“ = automatisch aus dem Beleg gelesen. Bitte mit dem Beleg vergleichen und bei Bedarf korrigieren.</p>}
        {r.suggestedBankTransactionId && <p className="muted">Passende Bankbuchung gefunden, wird verknüpft.</p>}
        <div className="row">
          <button disabled={busy} onClick={() => run(() => api.post(`/api/receipts/${r.id}/confirm`, { ...f, category: f.category || null, bankTransactionId: r.suggestedBankTransactionId }))}>Bestätigen und ablegen</button>
          <button className="secondary" disabled={busy} onClick={() => run(() => api.post(`/api/receipts/${r.id}/reject`))}>Verwerfen</button>
        </div>
      </> : <p>{r.filedName}</p>}
      <ErrorBox error={error} />
    </Card>
  )
}
