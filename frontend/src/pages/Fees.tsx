import { useEffect, useRef, useState } from 'react'
import { Link, useSearchParams } from 'react-router-dom'
import { api, date, eur, openFile, today } from '../api'
import ClaimList, { useFeePeople, type Claim, type WriteOff } from '../fees/ClaimList'
import ReminderLetters from '../fees/ReminderLetters'
import { Card, ErrorBox, Field, useAction, useLoad } from '../ui'
import CsvImport from '../components/CsvImport'
import BankQueue, { type ManualPayment, type NoFeeLine, type WaitingCredit } from '../fees/BankQueue'
import ImportSummary, { type ImportResult } from '../fees/ImportSummary'

type PreviewLine = { memberId: string; memberNumber: number; name: string; category: string; amount: number; reference: string; categoryLabel: string; withoutEmail: boolean }
type Suggestion = { claimId: string; memberId: string; number: number | null; name: string; reference: string; outstanding: number; dueDate: string }
export type UnsentNotices = { year: number; mails: number; letters: number; outstanding: number }
type Notices = { exempt: string[]; warnings: string[]; problems: string[] }
type MailFailure = { name: string; reference: string | null; reason: string; at: string }

export default function Fees({ praesidium }: { praesidium: boolean }) {
  const [params] = useSearchParams()
  const [year, setYear] = useState(+(params.get('jahr') ?? 0) || (new Date().getMonth() >= 9 ? new Date().getFullYear() + 1 : new Date().getFullYear()))
  const [due, setDue] = useState('')
  const [preview, setPreview] = useState<PreviewLine[] | null>(null)
  const [claims, error, reload] = useLoad(() => api.get<Claim[]>(`/api/fees/claims?year=${year}`), [year])
  const [unmatched, , reloadTx] = useLoad(() => api.get<WaitingCredit[]>('/api/fees/bank-transactions/unmatched'))
  const [noFee, , reloadNoFee] = useLoad(() => api.get<NoFeeLine[]>('/api/fees/bank-transactions/no-fee'))
  const [accounts] = useLoad(() => api.get<{ isMainBank: boolean }[]>('/api/cash/accounts'))
  const [failures, , reloadFailures] = useLoad(() => api.get<MailFailure[]>('/api/fees/mail-failures'))
  const [camt, setCamt] = useState<{ file: File; result: ImportResult } | null>(null)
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
  const [run, actionError, busy] = useAction(() => { reload(); reloadPeople(); reloadTx(); reloadNotices(); reloadUnsent(); reloadSuggestions(); reloadFailures() })
  const paymentsChanged = () => { reload(); reloadTx(); reloadNoFee(); reloadUnlinked(); reloadWriteOffs(); reloadSuggestions(); reloadUnsent() }
  const [runImport, importError, importing] = useAction(() => { reloadPeople() })
  const importCamt = (file: File, similar?: 'Skip' | 'Import') => runImport(async () => {
    const fd = new FormData(); fd.append('file', file)
    setCamt(null)
    setCamt({ file, result: await api.post<ImportResult>(`/api/fees/bank-import/camt053${similar ? `?similar=${similar}` : ''}`, fd) })
    paymentsChanged()
  })
  const open = (claims ?? []).filter(c => c.status === 'Open')
  const toPrint = (people ?? []).filter(p => p.withoutEmail && !p.left && open.some(c => c.memberId === p.memberId))
  const unmarked = open.filter(c => !c.notifiedOn && toPrint.some(p => p.memberId === c.memberId))
  const toMail = open.filter(c => !c.notifiedOn && !people?.some(p => p.memberId === c.memberId && p.left) && !toPrint.some(p => p.memberId === c.memberId))
  const noMainBank = accounts != null && !accounts.some(a => a.isMainBank)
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
        {notices?.problems.map(p => <p key={p} className="error">{p}</p>)}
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
        {failures != null && failures.length > 0 && <details className="warning">
          <summary>{failures.length === 1 ? 'Eine E-Mail konnte' : `${failures.length} E-Mails konnten`} nicht verschickt werden</summary>
          <ul>{failures.map(f => <li key={f.name + f.reference}>{f.name} ({f.reference}), {date(f.at)}: {f.reason}</li>)}</ul>
          <p>Vorschreibungen schickst du nach der Korrektur noch einmal ab. Erinnerungen versucht die App jeden Tag von selbst wieder.</p>
        </details>}
        {otherYears.map(u => <p key={u.year} className="warning">Auch für {u.year} {u.mails + u.letters === 1 ? 'ist eine Vorschreibung' : `sind ${u.mails + u.letters} Vorschreibungen`} nicht versendet. <button className="link" onClick={() => { setYear(u.year); setPreview(null) }}>{u.year} anzeigen</button></p>)}
        {msg && <p className="ok">{msg}</p>}
        <ErrorBox error={actionError ?? error} />
      </Card>

      <ReminderLetters onChanged={() => { reload(); reloadSuggestions() }} />

      <Card title="Kontoauszug importieren (CAMT.053)">
        {noMainBank && <p className="warning">Es gibt noch kein Hauptkonto, deshalb lässt sich nichts einlesen. Lege es zuerst bei <Link to="/kassa">Kassa</Link> an oder fest.</p>}
        <input type="file" disabled={importing || noMainBank} accept=".xml" onChange={e => {
          const file = e.target.files?.[0]
          if (!file) return
          void importCamt(file)
          e.target.value = ''
        }} />
        {camt && <ImportSummary result={camt.result} busy={importing} onDecide={similar => importCamt(camt.file, similar)} onChanged={paymentsChanged} />}
        <ErrorBox error={importError} />
      </Card>

      <Card title="Kontoauszug importieren (CSV)">
        <CsvImport onDone={paymentsChanged} />
      </Card>

      <BankQueue credits={unmatched ?? []} noFee={noFee ?? []} claims={open} writeOffs={writeOffs ?? []} payments={unlinked ?? []} refOf={id => claims?.find(c => c.id === id)?.reference ?? ''} onDone={paymentsChanged} />

      {(suggestions ?? []).length > 0 && <Card title="Vorschlag: Beendigung wegen Beitragsrückstand">
        <p className="muted">Nur ein Vorschlag. Beendet wird erst mit einem Beschluss aus einer Präsidiumssitzung, unter „Mitglieder“.</p>
        <ul className="plain">{suggestions!.map(s => <li key={s.claimId} className="choice">
          <div>{s.name}{s.number != null && ` (Nr. ${s.number})`}: {eur(s.outstanding)} offen seit {date(s.dueDate)} <span className="muted">{s.reference}</span></div>
          {praesidium && <Link className="tap" to={`/mitglieder?mitglied=${s.memberId}&austritt=Arrears`}>Zum Austritt</Link>}
        </li>)}</ul>
      </Card>}

      <ErrorBox error={peopleError ?? writeOffError} />
      <ClaimList year={year} claims={claims ?? []} people={people ?? []} writeOffs={writeOffs ?? []} praesidium={praesidium} onChanged={() => { paymentsChanged(); reloadPeople() }} />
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
