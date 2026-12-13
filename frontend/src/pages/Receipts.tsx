import { useEffect, useState, type ReactNode } from 'react'
import { api, date, eur, openFile, today } from '../api'
import { userManager } from '../auth'
import { jpegIfHeic } from '../receiptJpeg'
import { ReceiptBooking, TargetSelect, targetInput, targetKey, type Target } from '../cash/ReceiptLink'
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
          e.target.value = ''
          if (!file) return
          // A HEIC photo is turned into a JPEG by the browser, so that the text on it can be read.
          run(async () => {
            const fd = new FormData(); fd.append('file', await jpegIfHeic(file))
            await api.post(`/api/receipts?note=${encodeURIComponent(note)}`, fd); setNote('')
          })
        }} />
        <ErrorBox error={actionError} />
      </Card>
      <Card title="Belege" actions={<select aria-label="Status" value={status} onChange={e => setStatus(e.target.value)}>
        <option value="Pending">zu prüfen</option><option value="Confirmed">abgelegt</option><option value="Rejected">verworfen</option><option value="">alle</option></select>}>
        <ErrorBox error={error} />
        <table><tbody>{(list ?? []).map(r => (
          <tr key={r.id} className="clickable" onClick={() => setOpen(r)}>
            <td className="hide-sm">{date(r.receivedAt)}</td>
            <td className="wrap">{r.filedName ?? r.note ?? r.originalFileName}<br /><span className="muted">{r.sender}</span><div className="only-sm muted">{date(r.receivedAt)}</div></td>
            <td>{eur(r.amount ?? r.suggestedAmount)}</td>
            <td><Badge tone={r.status === 'Confirmed' ? 'ok' : r.status === 'Rejected' ? 'neutral' : 'warn'}>{{ Pending: 'zu prüfen', Confirmed: 'abgelegt', Rejected: 'verworfen' }[r.status]}</Badge></td>
          </tr>))}</tbody></table>
      </Card>
      {open && <ReceiptDetail key={open.id} r={open} onDone={() => { setOpen(null); reload() }} />}
    </>
  )
}

type CategoryHint = { category: string | null; source: string | null }

/** Category suggestion from earlier receipts of the same supplier. Only shown, never filled in or sent by itself. */
function useCategoryHint(on: boolean, supplier: string): CategoryHint | null {
  const [hint, setHint] = useState<{ supplier: string; hint: CategoryHint } | null>(null)
  useEffect(() => {
    if (!on || supplier.trim().length < 3) return
    let current = true
    const timer = setTimeout(() => {
      api.get<CategoryHint>(`/api/receipts/category-suggestion?supplier=${encodeURIComponent(supplier)}`)
        .then(h => { if (current) setHint({ supplier, hint: h }) }).catch(() => { if (current) setHint(null) })
    }, 400)
    return () => { current = false; clearTimeout(timer) }
  }, [on, supplier])
  return hint && hint.supplier === supplier ? hint.hint : null
}

function ReceiptDetail({ r, onDone }: { r: Receipt; onDone: () => void }) {
  const [img, setImg] = useState<string | null>(null)
  const [f, setF] = useState({ date: r.suggestedDate ?? today(), amount: r.suggestedAmount ?? 0, supplier: r.suggestedSupplier ?? '', category: '' })
  const [link] = useLoad(() => api.get<{ text: string | null }>(`/api/receipts/${r.id}/link`), [r.id])
  const [targets] = useLoad(() => (r.status === 'Pending' ? api.get<Target[]>('/api/receipts/targets') : Promise.resolve([])), [r.id])
  // The booking of the suggested bank line is preselected; the Kassier can change it.
  const [chosen, setChosen] = useState<string | null>(null)
  const suggestion = r.suggestedBankTransactionId ? targets?.find(t => t.bankLine === r.suggestedBankTransactionId) : undefined
  const suggested = suggestion ? targetKey(suggestion) : ''
  const target = chosen ?? suggested
  const [run, error, busy] = useAction(onDone)
  const hint = useCategoryHint(r.status === 'Pending', f.supplier)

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
        {hint?.category && f.category.trim() !== hint.category && <p className="suggestion" data-testid="category-hint">
          <strong>Vorschlag für die Kategorie:</strong> {hint.category} ({hint.source}). <button type="button" className="link" onClick={() => setF({ ...f, category: hint.category! })}>Übernehmen</button>
        </p>}
        {(r.suggestedDateByOcr || r.suggestedAmountByOcr || r.suggestedSupplierByOcr) &&
          <p className="muted">„erkannt“ = automatisch aus dem Beleg gelesen. Bitte mit dem Beleg vergleichen und bei Bedarf korrigieren.</p>}
        {link?.text ? <p>Gehört bereits zu: {link.text}</p> : <>
          <TargetSelect label="Gehört zu Buchung (kann auch später verknüpft werden)" value={target} onChange={setChosen} targets={targets ?? []} amount={f.amount} />
          {suggested && target === suggested && <p className="muted">Passende Bankbuchung gefunden. Bitte prüfen.</p>}
        </>}
        <div className="row">
          <button disabled={busy || !link || !targets} onClick={() => run(() => api.post(`/api/receipts/${r.id}/confirm`, { ...f, category: f.category || null, ...(link?.text ? {} : targetInput(target)) }))}>Bestätigen und ablegen</button>
          <button className="secondary" disabled={busy} onClick={() => run(() => api.post(`/api/receipts/${r.id}/reject`))}>Verwerfen</button>
        </div>
      </> : <>
        <p>{r.filedName}</p>
        {r.status === 'Confirmed' && <ReceiptBooking receiptId={r.id} amount={r.amount} />}
      </>}
      <ErrorBox error={error} />
    </Card>
  )
}
