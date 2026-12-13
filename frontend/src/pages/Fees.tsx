import { Fragment, useState } from 'react'
import { api, date, eur, openFile } from '../api'
import { Badge, Card, ErrorBox, Field, useAction, useLoad } from '../ui'
import CsvImport from '../components/CsvImport'
import PaymentForm from '../components/PaymentForm'

type Claim = { id: string; memberId: string; year: number; category: string; amount: number; paidAmount: number; dueDate: string; reference: string; status: string; dunningLevel: number; notifiedOn: string | null }
type PreviewLine = { memberId: string; memberNumber: number; name: string; category: string; amount: number; reference: string }
type Notices = { exempt: string[]; warnings: string[] }
type ManualPayment = { id: string; claimId: string; paymentDate: string; amount: number }
type Tx = { id: string; bookingDate: string; amount: number; counterpartyName: string | null; remittanceInfo: string | null }

export default function Fees() {
  const [year, setYear] = useState(new Date().getMonth() >= 9 ? new Date().getFullYear() + 1 : new Date().getFullYear())
  const [due, setDue] = useState('')
  const [preview, setPreview] = useState<PreviewLine[] | null>(null)
  const [claims, error, reload] = useLoad(() => api.get<Claim[]>(`/api/fees/claims?year=${year}`), [year])
  const [unmatched, , reloadTx] = useLoad(() => api.get<Tx[]>('/api/fees/bank-transactions/unmatched'))
  const [unlinked, , reloadUnlinked] = useLoad(() => api.get<ManualPayment[]>('/api/fees/payments/unlinked'))
  const [suggestions] = useLoad(() => api.get<Claim[]>('/api/fees/termination-suggestions'))
  const [notices, , reloadNotices] = useLoad(() => api.get<Notices>('/api/fees/runs/notices'))
  const [msg, setMsg] = useState<string | null>(null)
  const [paying, setPaying] = useState<string | null>(null)
  const [run, actionError, busy] = useAction(() => { reload(); reloadTx(); reloadNotices() })
  const open = (claims ?? []).filter(c => c.status === 'Open')

  return (
    <>
      <Card title={`Beitragslauf ${year}`} actions={<input type="number" className="short" value={year} onChange={e => setYear(+e.target.value)} />}>
        <div className="row">
          <Field label="Zahlungsziel"><input type="date" value={due} onChange={e => setDue(e.target.value)} /></Field>
          <button className="secondary" disabled={!due || busy} onClick={() => run(async () => setPreview(await api.get<PreviewLine[]>(`/api/fees/runs/${year}/preview?dueDate=${due}`)))}>Vorschau</button>
        </div>
        {notices?.warnings.map(w => <p key={w} className="warning">{w} Das Präsidium legt sie beim Mitglied unter „Haushalt“ fest.</p>)}
        {notices != null && notices.exempt.length > 0 && <p className="muted">Laut Mitgliedsart beitragsfrei: {notices.exempt.join(', ')}.</p>}
        {preview && <>
          <p>{preview.length} Mitglieder, davon {preview.filter(p => p.amount > 0).length} mit Beitrag, Summe {eur(preview.reduce((s, p) => s + p.amount, 0))}.</p>
          {preview.some(p => p.amount > 0) && <table>
            <thead><tr><th>Nr.</th><th>Name</th><th>Kategorie</th><th>Betrag</th></tr></thead>
            <tbody>{preview.filter(p => p.amount > 0).map(p => <tr key={p.memberId}><td>{p.memberNumber}</td><td>{p.name}</td><td>{p.category}</td><td>{eur(p.amount)}</td></tr>)}</tbody>
          </table>}
          <button disabled={busy} onClick={() => run(async () => { const r = await api.post<{ created: number }>(`/api/fees/runs/${year}`, { dueDate: due }); setMsg(`${r.created} Beiträge angelegt.`); setPreview(null) })}>Beiträge anlegen</button>
        </>}
        {open.some(c => !c.notifiedOn) && <button disabled={busy} onClick={() => run(async () => {
          const r = await api.post<{ sent: number; failed: number; withoutEmail: number }>(`/api/fees/runs/${year}/notify`)
          setMsg(`${r.sent} Beitragsvorschreibungen verschickt, ${r.failed} fehlgeschlagen, ${r.withoutEmail} ohne E-Mail.`)
        })}>Beitragsvorschreibungen per E-Mail senden ({open.filter(c => !c.notifiedOn).length})</button>}
        {msg && <p className="ok">{msg}</p>}
        <ErrorBox error={actionError ?? error} />
      </Card>

      <Card title="Kontoauszug importieren (CAMT.053)">
        <input type="file" accept=".xml" onChange={e => {
          const file = e.target.files?.[0]
          if (!file) return
          const fd = new FormData(); fd.append('file', file)
          run(async () => {
            const r = await api.post<{ read: number; new: number; duplicates: number; matched: number; unmatched: number }>('/api/fees/bank-import/camt053', fd)
            setMsg(`${r.read} Buchungen gelesen, ${r.new} neu, ${r.duplicates} schon bekannt, ${r.matched} Beiträge zugeordnet, ${r.unmatched} Gutschriften noch ohne Zuordnung (siehe unten).`)
          })
          e.target.value = ''
        }} />
      </Card>

      <Card title="Kontoauszug importieren (CSV)">
        <CsvImport onDone={() => { reload(); reloadTx() }} />
      </Card>

      {(unmatched ?? []).length > 0 && <Card title="Gutschriften ohne Zuordnung">
        <table><tbody>{unmatched!.map(t => <TxRow key={t.id} t={t} claims={open} payments={(unlinked ?? []).filter(p => p.amount === t.amount)} refOf={id => claims?.find(c => c.id === id)?.reference ?? ''} onDone={() => { reload(); reloadTx(); reloadUnlinked() }} />)}</tbody></table>
      </Card>}

      {(suggestions ?? []).length > 0 && <Card title="Vorschlag Beendigung wegen Rückstand">
        <p className="muted">Nur ein Vorschlag laut Statuten. Beendet wird erst mit Präsidiumsbeschluss unter „Mitglieder“.</p>
        <ul>{suggestions!.map(c => <li key={c.id}>{c.reference}: {eur(c.amount - c.paidAmount)} offen seit {date(c.dueDate)}</li>)}</ul>
      </Card>}

      <Card title={`Beiträge ${year}`}>
        <table>
          <thead><tr><th>Zahlungsreferenz</th><th>Betrag</th><th>Status</th><th></th></tr></thead>
          <tbody>{(claims ?? []).map(c => (
            <Fragment key={c.id}>
            <tr><td>{c.reference}</td><td>{eur(c.amount)}{c.status === 'Open' && c.paidAmount > 0 && <><br /><span className="muted">offen {eur(c.amount - c.paidAmount)}</span></>}</td>
              <td>{c.status === 'Paid' ? <Badge tone="ok">bezahlt</Badge> : c.dunningLevel > 0 ? <Badge tone="bad">Mahnstufe {c.dunningLevel}</Badge> : <Badge tone="warn">{c.paidAmount > 0 ? 'teilweise bezahlt' : 'offen'}</Badge>}</td>
              <td><button className="link" onClick={() => openFile(`/api/fees/claims/${c.id}/notice.pdf`)}>PDF</button>
                {c.status === 'Open' && <button className="link" onClick={() => setPaying(paying === c.id ? null : c.id)}>Zahlung erfassen</button>}</td></tr>
            {paying === c.id && <tr><td colSpan={4} style={{ whiteSpace: "normal" }}><PaymentForm claim={c} onCancel={() => setPaying(null)} onDone={() => { setPaying(null); reload(); reloadUnlinked() }} /></td></tr>}
            </Fragment>
          ))}</tbody>
        </table>
      </Card>
    </>
  )
}

function TxRow({ t, claims, payments, refOf, onDone }: { t: Tx; claims: Claim[]; payments: ManualPayment[]; refOf: (claimId: string) => string; onDone: () => void }) {
  const [claimId, setClaimId] = useState('')
  const [run, error, busy] = useAction(onDone)
  return (
    <tr>
      <td>{date(t.bookingDate)}</td><td>{eur(t.amount)}</td><td>{t.counterpartyName}<br /><span className="muted">{t.remittanceInfo}</span></td>
      <td>
        <select value={claimId} onChange={e => setClaimId(e.target.value)}><option value="">Beitrag wählen …</option>
          {claims.map(c => <option key={c.id} value={c.id}>{c.reference} ({eur(c.amount - c.paidAmount)})</option>)}
          {payments.length > 0 && <optgroup label="Bereits erfasste Überweisung">
            {payments.map(p => <option key={p.id} value={'p:' + p.id}>{refOf(p.claimId) || 'Beitrag'} vom {date(p.paymentDate)} ({eur(p.amount)})</option>)}
          </optgroup>}</select>
        <button className="secondary" disabled={!claimId || busy} onClick={() => run(() => claimId.startsWith('p:')
          ? api.post(`/api/fees/bank-transactions/${t.id}/link-payment`, { paymentId: claimId.slice(2) })
          : api.post(`/api/fees/bank-transactions/${t.id}/assign`, { claimId }))}>Zuordnen</button>
        <ErrorBox error={error} />
      </td>
    </tr>
  )
}
