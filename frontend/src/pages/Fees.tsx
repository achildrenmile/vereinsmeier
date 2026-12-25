import { useEffect, useRef, useState } from 'react'
import { Link, useSearchParams } from 'react-router-dom'
import { api, date, eur, openFile, today } from '../api'
import ClaimList, { useFeePeople, type Claim, type WriteOff } from '../fees/ClaimList'
import ReminderLetters from '../fees/ReminderLetters'
import { Card, ErrorBox, Field, useAction, useLoad } from '../ui'
import CsvImport from '../components/CsvImport'

type PreviewLine = { memberId: string; memberNumber: number; name: string; category: string; amount: number; reference: string; categoryLabel: string; withoutEmail: boolean }
type Suggestion = { claimId: string; memberId: string; number: number | null; name: string; reference: string; outstanding: number; dueDate: string }
export type UnsentNotices = { year: number; mails: number; letters: number; outstanding: number }
type Notices = { exempt: string[]; warnings: string[] }
type ManualPayment = { id: string; claimId: string; paymentDate: string; amount: number }
type Tx = { id: string; bookingDate: string; amount: number; counterpartyName: string | null; remittanceInfo: string | null }

export default function Fees({ praesidium }: { praesidium: boolean }) {
  const [params] = useSearchParams()
  const [year, setYear] = useState(+(params.get('jahr') ?? 0) || (new Date().getMonth() >= 9 ? new Date().getFullYear() + 1 : new Date().getFullYear()))
  const [due, setDue] = useState('')
  const [preview, setPreview] = useState<PreviewLine[] | null>(null)
  const [claims, error, reload] = useLoad(() => api.get<Claim[]>(`/api/fees/claims?year=${year}`), [year])
  const [unmatched, , reloadTx] = useLoad(() => api.get<Tx[]>('/api/fees/bank-transactions/unmatched'))
  const [unlinked, , reloadUnlinked] = useLoad(() => api.get<ManualPayment[]>('/api/fees/payments/unlinked'))
  const [suggestions, , reloadSuggestions] = useLoad(() => api.get<Suggestion[]>('/api/fees/termination-suggestions'))
  const [writeOffs, writeOffError, reloadWriteOffs] = useLoad(() => api.get<WriteOff[]>('/api/fees/write-offs'))
  const [notices, , reloadNotices] = useLoad(() => api.get<Notices>(`/api/fees/runs/notices?year=${year}`), [year])
  const [delivered, setDelivered] = useState({ mark: true, on: today() })
  const [unsent, , reloadUnsent] = useLoad(() => api.get<UnsentNotices[]>('/api/fees/unsent-notices'))
  // Right after the fee run the page goes on to sending: without a notice no period runs and nobody is reminded.
  const sendBox = useRef<HTMLDivElement>(null)
  const [toSending, setToSending] = useState(false)
  const [msg, setMsg] = useState<string | null>(null)
  const [people, peopleError, reloadPeople] = useFeePeople(year)
  const [run, actionError, busy] = useAction(() => { reload(); reloadPeople(); reloadTx(); reloadNotices(); reloadUnsent(); reloadSuggestions() })
  const open = (claims ?? []).filter(c => c.status === 'Open')
  const toPrint = (people ?? []).filter(p => p.withoutEmail && open.some(c => c.memberId === p.memberId))
  const unmarked = open.filter(c => !c.notifiedOn && toPrint.some(p => p.memberId === c.memberId))
  const toMail = open.filter(c => !c.notifiedOn && !toPrint.some(p => p.memberId === c.memberId))
  const otherYears = (unsent ?? []).filter(u => u.year !== year)
  useEffect(() => {
    if (!toSending || !sendBox.current) return
    sendBox.current.scrollIntoView({ block: 'center' })
    sendBox.current.focus()
    setToSending(false)
  }, [toSending, claims, people])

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
          {preview.some(p => p.amount > 0) && <table>
            <thead><tr><th>Nr.</th><th>Name</th><th>Kategorie</th><th>Betrag</th></tr></thead>
            <tbody>{preview.filter(p => p.amount > 0).map(p => <tr key={p.memberId}><td>{p.memberNumber}</td><td>{p.name}</td><td className="wrap">{p.categoryLabel}</td><td>{eur(p.amount)}</td></tr>)}</tbody>
          </table>}
          <button disabled={busy} onClick={() => run(async () => { const r = await api.post<{ created: number }>(`/api/fees/runs/${year}`, { dueDate: due }); setMsg(`${r.created} Beiträge angelegt.`); setPreview(null); setToSending(r.created > 0) })}>Beiträge anlegen</button>
        </>}
        {toMail.length + unmarked.length > 0 && <div className="notice" ref={sendBox} tabIndex={-1}>
          <p><strong>Vorschreibung nicht versendet: {toMail.length + unmarked.length}</strong></p>
          <p>Ohne Vorschreibung laufen keine Fristen, und es gehen keine Erinnerungen hinaus. Bitte jetzt versenden{unmarked.length > 0 && toMail.length > 0 ? ': per E-Mail und als Brief' : unmarked.length > 0 ? ' (als Brief)' : ''}.</p>
        </div>}
        {toMail.length > 0 && <button disabled={busy} onClick={() => run(async () => {
          const r = await api.post<{ sent: number; failed: number; withoutEmail: number }>(`/api/fees/runs/${year}/notify`)
          setMsg(`${r.sent} Beitragsvorschreibungen verschickt, ${r.failed} fehlgeschlagen, ${r.withoutEmail} ohne E-Mail.`)
        })}>Beitragsvorschreibungen per E-Mail senden ({toMail.length})</button>}
        {toPrint.length > 0 && <>
          <p>Ohne E-Mail-Adresse, bitte ausdrucken und verschicken: {toPrint.map(p => p.name).join(', ')}.</p>
          {unmarked.length > 0 && <div className="row">
            <label className="check"><input type="checkbox" checked={delivered.mark} onChange={e => setDelivered({ ...delivered, mark: e.target.checked })} />als zugestellt vermerken</label>
            {delivered.mark && <Field label="Datum der Zustellung"><input type="date" max={today()} value={delivered.on} onChange={e => setDelivered({ ...delivered, on: e.target.value })} /></Field>}
          </div>}
          <button className="secondary" disabled={busy || (unmarked.length > 0 && delivered.mark && !delivered.on)} onClick={() => run(async () => {
            await openFile(`/api/fees/runs/${year}/letters.pdf`)
            if (delivered.mark && unmarked.length > 0) {
              const r = await api.post<{ marked: number }>(`/api/fees/runs/${year}/letters/delivered`, { date: delivered.on, claimIds: unmarked.map(c => c.id) })
              setMsg(`${r.marked} ${r.marked === 1 ? 'Brief' : 'Briefe'} als zugestellt vermerkt.`)
            }
          })}>Briefe als PDF ({toPrint.length})</button>
        </>}
        {otherYears.map(u => <p key={u.year} className="warning">Auch für {u.year} {u.mails + u.letters === 1 ? 'ist eine Vorschreibung' : `sind ${u.mails + u.letters} Vorschreibungen`} nicht versendet. <button className="link" onClick={() => { setYear(u.year); setPreview(null) }}>{u.year} anzeigen</button></p>)}
        {msg && <p className="ok">{msg}</p>}
        <ErrorBox error={actionError ?? error} />
      </Card>

      <ReminderLetters onChanged={() => { reload(); reloadSuggestions() }} />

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
        <table><tbody>{unmatched!.map(t => <TxRow key={t.id} t={t} claims={open} writeOffs={writeOffs ?? []} payments={(unlinked ?? []).filter(p => p.amount === t.amount)} refOf={id => claims?.find(c => c.id === id)?.reference ?? ''} onDone={() => { reload(); reloadTx(); reloadUnlinked(); reloadWriteOffs() }} />)}</tbody></table>
      </Card>}

      {(suggestions ?? []).length > 0 && <Card title="Vorschlag: Beendigung wegen Beitragsrückstand">
        <p className="muted">Nur ein Vorschlag. Beendet wird erst mit einem Beschluss aus einer Präsidiumssitzung, unter „Mitglieder“.</p>
        <ul className="plain">{suggestions!.map(s => <li key={s.claimId} className="choice">
          <div>{s.name}{s.number != null && ` (Nr. ${s.number})`}: {eur(s.outstanding)} offen seit {date(s.dueDate)} <span className="muted">{s.reference}</span></div>
          {praesidium && <Link className="tap" to={`/mitglieder?mitglied=${s.memberId}&austritt=Arrears`}>Zum Austritt</Link>}
        </li>)}</ul>
      </Card>}

      <ErrorBox error={peopleError ?? writeOffError} />
      <ClaimList year={year} claims={claims ?? []} people={people ?? []} writeOffs={writeOffs ?? []} praesidium={praesidium} onChanged={() => { reload(); reloadWriteOffs(); reloadPeople(); reloadUnlinked(); reloadSuggestions() }} />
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
    {letters.length > 0 && <p className="warning">Ohne E-Mail-Adresse, bekommen einen Brief: {letters.map(l => `${l.name} (Nr. ${l.memberNumber})`).join(', ')}. Das PDF zum Ausdrucken gibt es nach dem Anlegen der Beiträge.</p>}
  </>
}

/** Same idea as the matching on the server: only letters and digits count. */
const plain = (s: string) => s.toUpperCase().replace(/[^A-Z0-9]/g, '')

function TxRow({ t, claims, writeOffs, payments, refOf, onDone }: { t: Tx; claims: Claim[]; writeOffs: WriteOff[]; payments: ManualPayment[]; refOf: (claimId: string) => string; onDone: () => void }) {
  const [claimId, setClaimId] = useState('')
  const late = writeOffs.find(w => plain(t.remittanceInfo ?? '').includes(plain(w.reference)))
  const [run, error, busy] = useAction(onDone)
  const actions = <>
    <select value={claimId} onChange={e => setClaimId(e.target.value)}><option value="">Beitrag wählen …</option>
      {claims.map(c => <option key={c.id} value={c.id}>{c.reference} ({eur(c.amount - c.paidAmount)})</option>)}
      {payments.length > 0 && <optgroup label="Bereits erfasste Überweisung">
        {payments.map(p => <option key={p.id} value={'p:' + p.id}>{refOf(p.claimId) || 'Beitrag'} vom {date(p.paymentDate)} ({eur(p.amount)})</option>)}
      </optgroup>}
      {writeOffs.length > 0 && <optgroup label="Abgeschriebener Beitrag">
        {writeOffs.map(w => <option key={w.claimId} value={'w:' + w.claimId}>{w.reference} {w.name} (abgeschrieben {eur(w.amount)})</option>)}
      </optgroup>}</select>
    <button className="secondary" disabled={!claimId || busy} onClick={() => run(() => claimId.startsWith('p:')
      ? api.post(`/api/fees/bank-transactions/${t.id}/link-payment`, { paymentId: claimId.slice(2) })
      : claimId.startsWith('w:') ? api.post(`/api/fees/bank-transactions/${t.id}/assign-written-off`, { claimId: claimId.slice(2) })
      : api.post(`/api/fees/bank-transactions/${t.id}/assign`, { claimId }))}>Zuordnen</button>
    <ErrorBox error={error} />
  </>
  // On a phone the choice gets a line of its own below the credit.
  return <>
    <tr>
      <td><span className="hide-sm">{date(t.bookingDate)}</span><span className="only-sm">{eur(t.amount)}<br /><span className="muted">{date(t.bookingDate)}</span></span></td>
      <td className="hide-sm">{eur(t.amount)}</td><td className="wrap">{t.counterpartyName}<br /><span className="muted">{t.remittanceInfo}</span>
        {late && <p className="warning">Der Beitrag {late.reference} ({late.name}) wurde am {date(late.at)} abgeschrieben. Bitte entscheiden, wohin die Zahlung gehört.</p>}</td>
      <td className="hide-sm">{actions}</td>
    </tr>
    <tr className="only-sm"><td colSpan={2} className="wrap">{actions}</td></tr>
  </>
}
