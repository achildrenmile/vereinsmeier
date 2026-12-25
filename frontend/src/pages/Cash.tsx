import { useState } from 'react'
import { api, date, download, eur, today } from '../api'
import { Badge, Card, ErrorBox, Field, useAction, useLoad } from '../ui'
import { ApprovalInfo, OpenApprovals, type Approval, type Approvals } from '../cash/Approvals'
import { EntryReceipt, ReceiptSelect } from '../cash/ReceiptLink'
import ReasonForm from '../components/ReasonForm'
import YearEnd from './YearEnd'

type Account = { id: string; name: string; kind: string; isMainBank: boolean }
type Entry = { id: string; accountId: string; date: string; amount: number; category: string; counterparty: string | null; text: string; status: string; reviewPending: boolean; createdBy: string; receiptId: string | null; feeClaimId: string | null; applicationId: string | null; bankTransactionId: string | null; voidReason: string | null; voidedBy: string | null; voidedAt: string | null; voidPending: boolean }
type Report = { year: number; categories: { category: string; income: number; expense: number }[]; income: number; expense: number; result: number; accounts: { name: string; opening: number; closing: number }[]; drafts: number; toReview: number; uncategorized: number; withoutReceipt: number; closed: boolean }

export default function Cash({ canWrite, canClose }: { canWrite: boolean; canClose: boolean }) {
  const [year, setYear] = useState(new Date().getFullYear())
  const [accounts, , reloadAcc] = useLoad(() => api.get<Account[]>('/api/cash/accounts'))
  const [entries, error, reload] = useLoad(() => api.get<Entry[]>(`/api/cash/entries?year=${year}`), [year])
  const [report, , reloadReport] = useLoad(() => api.get<Report>(`/api/cash/years/${year}/report`), [year])
  const [approvals, , reloadApprovals] = useLoad(() => (canWrite ? api.get<Approvals>(`/api/cash/approvals?year=${year}`) : Promise.resolve(null)), [year])
  const [waiting, , reloadWaiting] = useLoad(() => (canWrite ? api.get<Approvals>('/api/cash/approvals') : Promise.resolve(null)), [])
  const [f, setF] = useState({ accountId: '', date: today(), amount: '', category: '', counterparty: '', text: '', receiptId: '' })
  const [acc, setAcc] = useState({ name: '', kind: 'Cash', openingBalance: '0', openingDate: `${new Date().getFullYear()}-01-01`, isMainBank: false })
  const refresh = () => { reload(); reloadReport(); reloadAcc(); reloadApprovals(); reloadWaiting() }
  const [run, actionError, busy] = useAction(refresh)
  const over = year < new Date().getFullYear()
  const banks = (accounts ?? []).filter(a => a.kind === 'Bank')
  const accName = (id: string) => accounts?.find(a => a.id === id)?.name ?? ''

  return (
    <>
      <Card title={`Kassabuch ${year}`} actions={<input type="number" className="short" value={year} onChange={e => setYear(+e.target.value)} />}>
        {report && <>
          <div className="tiles small">
            <div><span className="muted">Einnahmen</span><b>{eur(report.income)}</b></div>
            <div><span className="muted">Ausgaben</span><b>{eur(report.expense)}</b></div>
            <div><span className="muted">Ergebnis</span><b>{eur(report.result)}</b></div>
          </div>
          <table><tbody>{report.accounts.map(a => <tr key={a.name}><td>{a.name}</td><td>Anfang {eur(a.opening)}</td><td>Ende {eur(a.closing)}</td></tr>)}</tbody></table>
          {report.closed && <p><Badge>abgeschlossen</Badge></p>}
          <p className="muted">{report.drafts} zur Freigabe: Ausgaben über der Grenze, die unten bei „Buchungen“ der Präsident und ein Vizepräsident freigeben müssen.</p>
          <p className="muted">{report.uncategorized} ohne Kategorie: Trage unten bei „Buchungen“ eine Kategorie ein. Sonst lässt sich das Jahr nicht abschließen.</p>
          <p className="muted">{report.withoutReceipt} Ausgaben ohne Beleg: Lege die Belege bei „Belege“ ab.</p>
          <p className="muted">{report.toReview} nachträglich zu prüfen: Abbuchungen über der Grenze, die schon vom Konto abgegangen sind.</p>
          {canClose && !report.closed && report.toReview > 0 && <p className="warning">{report.toReview} {report.toReview === 1 ? 'Abbuchung ist' : 'Abbuchungen sind'} noch nachträglich zu prüfen. Das Jahr kann trotzdem abgeschlossen werden; die Prüfung bleibt danach möglich.</p>}
          <div className="row">
            <button className="secondary" onClick={() => run(() => download(`/api/cash/years/${year}/export.csv`, `kassabuch-${year}.csv`))}>CSV für Rechnungsprüfer</button>
            {canClose && !report.closed && over && <button className="secondary" disabled={busy} onClick={() => { if (confirm(`Das Jahr ${year} endgültig abschließen? Danach lässt sich in ${year} nichts mehr buchen, ändern oder stornieren. Das kann niemand rückgängig machen.`)) void run(() => api.post(`/api/cash/years/${year}/close`)) }}>Jahr abschließen</button>}
          </div>
          {canClose && !report.closed && !over && <p className="muted">Abschließen kannst du das Jahr {year} ab 1.1.{year + 1}.</p>}
        </>}
        <ErrorBox error={actionError ?? error} />
      </Card>

      <OpenApprovals list={waiting?.items ?? []} notice={canClose ? waiting?.notice ?? null : null} onDone={refresh} />

      {report && <YearEnd year={year} canWrite={canWrite} closed={report.closed} onChange={reloadReport} />}

      {canWrite && (accounts ?? []).length > 0 && <Card title="Buchung erfassen">
        <div className="grid2">
          <Field label="Konto"><select value={f.accountId} onChange={e => setF({ ...f, accountId: e.target.value })}><option value="">–</option>
            {accounts!.map(a => <option key={a.id} value={a.id}>{a.name}</option>)}</select></Field>
          <Field label="Datum"><input type="date" value={f.date} onChange={e => setF({ ...f, date: e.target.value })} /></Field>
          <Field label="Betrag (Ausgabe negativ)"><input type="number" step="0.01" value={f.amount} onChange={e => setF({ ...f, amount: e.target.value })} /></Field>
          <Field label="Kategorie"><input value={f.category} onChange={e => setF({ ...f, category: e.target.value })} /></Field>
          <Field label="Gegenpartei"><input value={f.counterparty} onChange={e => setF({ ...f, counterparty: e.target.value })} /></Field>
          <Field label="Text"><input value={f.text} onChange={e => setF({ ...f, text: e.target.value })} /></Field>
          <ReceiptSelect key={entries?.length} value={f.receiptId} amount={+f.amount} onChange={id => setF({ ...f, receiptId: id })} />
        </div>
        <button disabled={busy || !f.accountId || !f.amount} onClick={() => run(async () => {
          await api.post('/api/cash/entries', { ...f, amount: +f.amount, counterparty: f.counterparty || null, receiptId: f.receiptId || null })
          setF({ ...f, amount: '', category: '', counterparty: '', text: '', receiptId: '' })
        })}>Buchen</button>
      </Card>}

      <Card title="Buchungen">
        <table><tbody>{(entries ?? []).map(e => <EntryRow key={e.id} e={e} account={accName(e.accountId)} canWrite={canWrite} closed={report?.closed ?? true} approval={approvals?.items.find(a => a.entryId === e.id)} onDone={refresh} />)}</tbody></table>
      </Card>

      {canWrite && banks.length > 0 && !banks.some(a => a.isMainBank) && <Card title="Hauptkonto festlegen">
        <p className="warning">Kein Bankkonto ist als Hauptkonto festgelegt. Ohne Hauptkonto lässt sich bei „Beiträge“ kein Kontoauszug einlesen.</p>
        <div className="row">{banks.map(a => <button key={a.id} className="secondary" disabled={busy} onClick={() => run(() => api.post(`/api/cash/accounts/${a.id}/main-bank`))}>{a.name} ist das Hauptkonto</button>)}</div>
      </Card>}

      {canWrite && <Card title="Konto anlegen">
        <div className="grid2">
          <Field label="Name"><input value={acc.name} onChange={e => setAcc({ ...acc, name: e.target.value })} /></Field>
          <Field label="Art"><select value={acc.kind} onChange={e => setAcc({ ...acc, kind: e.target.value })}><option value="Cash">Handkassa</option><option value="Bank">Bank</option></select></Field>
          <Field label="Anfangsstand"><input type="number" step="0.01" value={acc.openingBalance} onChange={e => setAcc({ ...acc, openingBalance: e.target.value })} /></Field>
          <Field label="Stichtag"><input type="date" value={acc.openingDate} onChange={e => setAcc({ ...acc, openingDate: e.target.value })} /></Field>
        </div>
        {acc.kind === 'Bank' && <label className="check"><input type="checkbox" checked={acc.isMainBank} onChange={e => setAcc({ ...acc, isMainBank: e.target.checked })} />Hauptkonto: Der Kontoauszug-Import bei „Beiträge“ bucht auf dieses Konto. Es kann nur ein Hauptkonto geben.</label>}
        <button className="secondary" disabled={busy || !acc.name} onClick={() => run(async () => {
          // The checkbox is hidden for a cash account, so a tick from before must not be sent.
          await api.post('/api/cash/accounts', { ...acc, openingBalance: +acc.openingBalance, isMainBank: acc.kind === 'Bank' && acc.isMainBank })
          setAcc({ ...acc, name: '', openingBalance: '0', isMainBank: false })
        })}>Anlegen</button>
      </Card>}
    </>
  )
}

function EntryRow({ e, account, canWrite, closed, approval, onDone }: { e: Entry; account: string; canWrite: boolean; closed: boolean; approval?: Approval; onDone: () => void }) {
  const [cat, setCat] = useState<string | null>(null)
  const voided = e.status === 'Voided'
  const editable = canWrite && !closed && !voided && !e.voidPending
  const linked = e.feeClaimId != null || e.applicationId != null
  const uncategorized = e.category === 'Nicht zugeordnet'
  const [run, error, busy] = useAction(() => { setCat(null); onDone() })
  const status = voided ? <><Badge>storniert</Badge><div className="muted">{date(e.voidedAt)} von {e.voidedBy}: {e.voidReason}</div></> : approval ? <ApprovalInfo a={approval} onDone={onDone} />
    : e.status === 'Draft' ? <Badge tone="warn">Entwurf</Badge> : e.voidPending ? <Badge tone="warn">Storno wartet auf Freigabe</Badge> : e.reviewPending ? <Badge tone="warn">nachträglich zu prüfen</Badge> : null
  return (
    <tr>
      <td className={e.amount < 0 ? 'only-sm neg' : 'only-sm'}>{voided ? <s>{eur(e.amount)}</s> : eur(e.amount)}<br /><span className="muted">{date(e.date)}</span></td>
      <td className="hide-sm">{date(e.date)}</td><td className="hide-sm">{account}</td><td className={e.amount < 0 ? 'hide-sm neg' : 'hide-sm'}>{voided ? <s>{eur(e.amount)}</s> : eur(e.amount)}</td>
      <td className="wrap">{editable && !linked && (uncategorized || cat !== null)
        ? <><input className="short" aria-label="Kategorie" value={cat ?? ''} onChange={x => setCat(x.target.value)} placeholder="Kategorie" />
            <button className="secondary" disabled={!cat?.trim() || busy} onClick={() => run(() => api.post(`/api/cash/entries/${e.id}/categorize`, { category: cat, receiptId: null }))}>Speichern</button>
            {!uncategorized && <button className="link" onClick={() => setCat(null)}>Abbrechen</button>}</>
        : <>{voided ? <s>{e.category}</s> : e.category}{editable && !linked && <> <button className="link" onClick={() => setCat(e.category)}>Kategorie ändern</button></>}</>}<br /><span className="muted">{e.counterparty} {e.text}</span><div className="only-sm muted">{account}</div>
        {editable && e.bankTransactionId == null && e.applicationId == null && <ReasonForm label="Stornieren" confirm="Buchung stornieren" onSubmit={reason => api.post(`/api/cash/entries/${e.id}/void`, { reason })} onDone={onDone}>
          Die Buchung bleibt mit deiner Begründung sichtbar, zählt aber nicht mehr. Ein Beleg wird wieder frei.{e.feeClaimId && ' Auch die Zahlung beim Beitrag wird storniert, der Beitrag ist dann wieder offen.'}{e.category === 'Umbuchung' && ' Eine Umbuchung besteht aus zwei Buchungen: Storniere beide.'}{e.status !== 'Draft' && ' Beträge über der Freigabegrenze zählen, bis das Präsidium den Storno freigibt.'}
        </ReasonForm>}
        {voided ? null : canWrite ? <EntryReceipt entry={e} closed={closed} onDone={onDone} /> : e.receiptId && <div><Badge tone="ok">Beleg vorhanden</Badge></div>}
        <div className="only-sm">{status}<ErrorBox error={error} /></div></td>
      <td className="wrap hide-sm">{status}<ErrorBox error={error} /></td>
    </tr>
  )
}
