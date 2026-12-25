import { useState } from 'react'
import { api, date, eur, openFile } from '../api'
import { Badge, Card, ErrorBox, useAction, useLoad } from '../ui'

export type BalanceLine = {
  accountId: string; name: string; kind: 'Bank' | 'Cash'; bookBalance: number
  statementBalance: number | null; statementDate: string | null; source: 'Manual' | 'Camt053' | null; recordedBy: string | null
  difference: number | null; acknowledged: boolean; acknowledgedNote: string | null; acknowledgedBy: string | null; ok: boolean
  imported: { date: string; amount: number } | null
}

/** Year-end section of the cash book: statement PDF and balance check against the bank statement (UC-K-03). */
export default function YearEnd({ year, canWrite, closed, onChange }: { year: number; canWrite: boolean; closed: boolean; onChange: () => void }) {
  const [lines, error, reload] = useLoad(() => api.get<BalanceLine[]>(`/api/cash/years/${year}/balance-check`), [year])
  const [pdfError, setPdfError] = useState<string | null>(null)
  const done = () => { reload(); onChange() }

  return (
    <Card title={`Jahresabschluss ${year}`} actions={
      <button className="secondary" onClick={() => openFile(`/api/cash/years/${year}/statement.pdf`).catch(e => setPdfError(String(e.message ?? e)))}>
        Einnahmen-Ausgaben-Rechnung (PDF)
      </button>}>
      <p className="muted">Kontostand laut Kontoauszug zum 31.12. mit dem Buchstand vergleichen. Eine Differenz muss geklärt oder begründet werden, bevor das Jahr abgeschlossen werden kann.</p>
      <table>
        <thead><tr><th>Konto</th><th>Buchstand</th><th className="hide-sm">Laut Auszug</th><th>Differenz</th><th className="hide-sm"></th></tr></thead>
        <tbody>{(lines ?? []).map(l => <BalanceRow key={l.accountId} year={year} l={l} canWrite={canWrite && !closed} onDone={done} />)}</tbody>
      </table>
      <ErrorBox error={pdfError ?? error} />
    </Card>
  )
}

function BalanceRow({ year, l, canWrite, onDone }: { year: number; l: BalanceLine; canWrite: boolean; onDone: () => void }) {
  const [amount, setAmount] = useState('')
  const [note, setNote] = useState('')
  const [run, error, busy] = useAction(() => { setAmount(''); setNote(''); onDone() })
  const url = `/api/cash/years/${year}/balance-check/${l.accountId}`
  const status = l.statementBalance == null
    ? <Badge tone={l.kind === 'Bank' ? 'warn' : 'neutral'}>{l.kind === 'Bank' ? 'fehlt' : 'optional'}</Badge>
    : l.difference === 0 ? <Badge tone="ok">stimmt</Badge>
    : l.acknowledged ? <Badge tone="warn">bestätigt</Badge> : <Badge tone="bad">offen</Badge>

  const statement = <>{l.statementBalance == null ? '–' : eur(l.statementBalance)}
    {l.statementDate && <><br /><span className="muted">{date(l.statementDate)}{l.source === 'Camt053' ? ' · camt.053' : ''} · {l.recordedBy}</span></>}</>
  const actions = <>
    {canWrite && <div className="row">
      {l.imported && <button className="secondary" disabled={busy} onClick={() => run(() => api.put(url, { statementBalance: null, useImported: true }))}>
        Aus Auszug {date(l.imported.date)} übernehmen ({eur(l.imported.amount)})</button>}
      <input type="number" step="0.01" placeholder="Stand laut Auszug" value={amount} onChange={e => setAmount(e.target.value)} />
      <button className="secondary" disabled={busy || amount === ''} onClick={() => run(() => api.put(url, { statementBalance: +amount, useImported: false }))}>Erfassen</button>
    </div>}
    {canWrite && l.difference != null && l.difference !== 0 && !l.acknowledged && <div className="row">
      <input placeholder="Begründung der Differenz" value={note} onChange={e => setNote(e.target.value)} />
      <button className="secondary" disabled={busy || !note.trim()} onClick={() => run(() => api.post(`${url}/acknowledge`, { note }))}>Differenz bestätigen</button>
    </div>}
    <ErrorBox error={error} />
  </>

  const early = l.source !== 'Manual' ? l.statementDate ?? l.imported?.date : null
  const earlyHint = early && early !== `${year}-12-31` && (l.statementBalance == null || l.source === 'Camt053')
    ? <p className="warning">Der eingelesene Stand ist vom {date(early)}, nicht vom 31.12. Er passt nur, wenn danach nichts mehr gebucht wurde. Sonst trage den Stand vom 31.12. ein.</p> : null

  // On a phone the statement and the actions get a line of their own below the account.
  return <>
    <tr>
      <td className="wrap">{l.name}<br /><span className="muted">{l.kind === 'Bank' ? 'Bank' : 'Kassa (Kassasturz)'}</span></td>
      <td>{eur(l.bookBalance)}</td>
      <td className="hide-sm">{statement}</td>
      <td className={l.difference ? 'neg wrap' : 'wrap'}>{l.difference == null ? '–' : eur(l.difference)}
        {l.acknowledgedNote && <><br /><span className="muted">{l.acknowledgedBy}: {l.acknowledgedNote}</span></>}</td>
      <td className="hide-sm">{status}{earlyHint}{actions}</td>
    </tr>
    <tr className="only-sm"><td colSpan={3} className="wrap">{status} laut Auszug: {statement}{earlyHint}{actions}</td></tr>
  </>
}
