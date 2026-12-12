import { useState } from 'react'
import { Link } from 'react-router-dom'
import { api, date, eur, openFile } from '../api'
import ClaimList, { useFeePeople, type Claim } from '../fees/ClaimList'
import { Card, ErrorBox, Field, useAction, useLoad } from '../ui'
import CsvImport from '../components/CsvImport'

type PreviewLine = { memberId: string; memberNumber: number; name: string; category: string; amount: number; reference: string; categoryLabel: string; withoutEmail: boolean }
type Suggestion = { claimId: string; memberId: string; number: number | null; name: string; reference: string; outstanding: number; dueDate: string }
type Notices = { exempt: string[]; warnings: string[] }
type ManualPayment = { id: string; claimId: string; paymentDate: string; amount: number }
type Tx = { id: string; bookingDate: string; amount: number; counterpartyName: string | null; remittanceInfo: string | null }

export default function Fees({ praesidium }: { praesidium: boolean }) {
  const [year, setYear] = useState(new Date().getMonth() >= 9 ? new Date().getFullYear() + 1 : new Date().getFullYear())
  const [due, setDue] = useState('')
  const [preview, setPreview] = useState<PreviewLine[] | null>(null)
  const [claims, error, reload] = useLoad(() => api.get<Claim[]>(`/api/fees/claims?year=${year}`), [year])
  const [unmatched, , reloadTx] = useLoad(() => api.get<Tx[]>('/api/fees/bank-transactions/unmatched'))
  const [unlinked, , reloadUnlinked] = useLoad(() => api.get<ManualPayment[]>('/api/fees/payments/unlinked'))
  const [suggestions, , reloadSuggestions] = useLoad(() => api.get<Suggestion[]>('/api/fees/termination-suggestions'))
  const [notices, , reloadNotices] = useLoad(() => api.get<Notices>('/api/fees/runs/notices'))
  const [msg, setMsg] = useState<string | null>(null)
  const [people, peopleError, reloadPeople] = useFeePeople(year)
  const [run, actionError, busy] = useAction(() => { reload(); reloadPeople(); reloadTx(); reloadNotices() })
  const open = (claims ?? []).filter(c => c.status === 'Open')
  const toPrint = (people ?? []).filter(p => p.withoutEmail && open.some(c => c.memberId === p.memberId))
  const toMail = open.filter(c => !c.notifiedOn && !toPrint.some(p => p.memberId === c.memberId))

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
          <PreviewTable lines={preview} />
          <p>{preview.length} Mitglieder, davon {preview.filter(p => p.amount > 0).length} mit Beitrag, Summe {eur(preview.reduce((s, p) => s + p.amount, 0))}.</p>
          <button disabled={busy} onClick={() => run(async () => { const r = await api.post<{ created: number }>(`/api/fees/runs/${year}`, { dueDate: due }); setMsg(`${r.created} Forderungen angelegt.`); setPreview(null) })}>Forderungen anlegen</button>
        </>}
        {toMail.length > 0 && <button disabled={busy} onClick={() => run(async () => {
          const r = await api.post<{ sent: number; failed: number; withoutEmail: number }>(`/api/fees/runs/${year}/notify`)
          setMsg(`${r.sent} Vorschreibungen verschickt, ${r.failed} fehlgeschlagen, ${r.withoutEmail} ohne E-Mail.`)
        })}>Vorschreibungen per E-Mail senden ({toMail.length})</button>}
        {toPrint.length > 0 && <>
          <p>Ohne E-Mail-Adresse, bitte ausdrucken und verschicken: {toPrint.map(p => p.name).join(', ')}.</p>
          <button className="secondary" disabled={busy} onClick={() => run(() => openFile(`/api/fees/runs/${year}/letters.pdf`))}>Briefe als PDF ({toPrint.length})</button>
        </>}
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
            setMsg(`${r.read} Buchungen gelesen, ${r.new} neu, ${r.duplicates} schon bekannt, ${r.matched} Beiträge zugeordnet, ${r.unmatched} Gutschriften offen.`)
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

      {(suggestions ?? []).length > 0 && <Card title="Vorschlag Beendigung wegen Rückstand (§ 9)">
        <p className="muted">Nur ein Vorschlag. Beendet wird erst mit Präsidiumsbeschluss unter „Mitglieder“.</p>
        <ul className="plain">{suggestions!.map(s => <li key={s.claimId} className="choice">
          <div>{s.name}{s.number != null && ` (Nr. ${s.number})`}: {eur(s.outstanding)} offen seit {date(s.dueDate)} <span className="muted">{s.reference}</span></div>
          {praesidium && <Link className="tap" to={`/mitglieder?mitglied=${s.memberId}&austritt=Arrears`}>Zum Austritt</Link>}
        </li>)}</ul>
      </Card>}

      <ErrorBox error={peopleError} />
      <ClaimList year={year} claims={claims ?? []} people={people ?? []} onChanged={() => { reload(); reloadPeople(); reloadUnlinked(); reloadSuggestions() }} />
    </>
  )
}

/** Number and sum per category, and who needs a letter (UC-F-01). */
function PreviewTable({ lines }: { lines: PreviewLine[] }) {
  const groups = new Map<string, PreviewLine[]>()
  for (const l of lines) groups.set(l.categoryLabel, [...(groups.get(l.categoryLabel) ?? []), l])
  const letters = lines.filter(l => l.withoutEmail && l.amount > 0)
  return <>
    <table>
      <thead><tr><th>Kategorie</th><th>Mitglieder</th><th>Summe</th></tr></thead>
      <tbody>{[...groups].map(([label, g]) => <tr key={label}><td className="wrap">{label}</td><td>{g.length}</td><td>{eur(g.reduce((s, l) => s + l.amount, 0))}</td></tr>)}</tbody>
    </table>
    {letters.length > 0 && <p className="warning">Ohne E-Mail-Adresse, bekommen einen Brief: {letters.map(l => `${l.name} (Nr. ${l.memberNumber})`).join(', ')}. Das PDF zum Ausdrucken gibt es nach dem Anlegen der Forderungen.</p>}
  </>
}

function TxRow({ t, claims, payments, refOf, onDone }: { t: Tx; claims: Claim[]; payments: ManualPayment[]; refOf: (claimId: string) => string; onDone: () => void }) {
  const [claimId, setClaimId] = useState('')
  const [run, error, busy] = useAction(onDone)
  return (
    <tr>
      <td>{date(t.bookingDate)}</td><td>{eur(t.amount)}</td><td>{t.counterpartyName}<br /><span className="muted">{t.remittanceInfo}</span></td>
      <td>
        <select value={claimId} onChange={e => setClaimId(e.target.value)}><option value="">Forderung wählen …</option>
          {claims.map(c => <option key={c.id} value={c.id}>{c.reference} ({eur(c.amount - c.paidAmount)})</option>)}
          {payments.length > 0 && <optgroup label="Bereits erfasste Überweisung">
            {payments.map(p => <option key={p.id} value={'p:' + p.id}>{refOf(p.claimId) || 'Forderung'} vom {date(p.paymentDate)} ({eur(p.amount)})</option>)}
          </optgroup>}</select>
        <button className="secondary" disabled={!claimId || busy} onClick={() => run(() => claimId.startsWith('p:')
          ? api.post(`/api/fees/bank-transactions/${t.id}/link-payment`, { paymentId: claimId.slice(2) })
          : api.post(`/api/fees/bank-transactions/${t.id}/assign`, { claimId }))}>Zuordnen</button>
        <ErrorBox error={error} />
      </td>
    </tr>
  )
}
