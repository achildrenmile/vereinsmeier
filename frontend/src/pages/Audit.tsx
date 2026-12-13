import { useState } from 'react'
import { api, date, download, eur, openFile, today } from '../api'
import { Badge, Card, ErrorBox, Field, useAction, useLoad } from '../ui'

const pre = { whiteSpace: 'pre-wrap' } as const

type Entry = { id: string; date: string; amount: number; category: string; counterparty: string | null; text: string }
type Finding = {
  id: string; year: number; text: string; cashEntryId: string | null; entry: Omit<Entry, 'id'> | null; status: 'Open' | 'Resolved'
  createdBy: string; createdAt: string; response: string | null; respondedBy: string | null; respondedAt: string | null
  resolvedBy: string | null; resolvedAt: string | null
}
type Report = { year: number; date: string; auditors: string; result: string; recommendation: 'Recommended' | 'NotRecommended'; remarks: string | null; updatedBy: string | null; createdBy: string }
type Overview = {
  auditors: string[]; statementDue: string; statementOn: string | null; statementOverdue: boolean
  auditDue: string; auditedOn: string | null; auditOverdue: boolean
  year: number; reportNote: string | null; writeRefusal: string | null
}
type ReceiptRef = { id: string; date: string | null; amount: number | null; supplier: string | null; category: string | null; filedName: string | null; originalFileName: string }

/** Audit by the Rechnungsprüfer (UC-K-04): findings with answers, audit report and its PDF. */
export default function Audit({ canAudit: isAuditor, canAnswer }: { canAudit: boolean; canAnswer: boolean }) {
  const [year, setYear] = useState(() => new Date().getFullYear() - 1)
  const [findings, error, reload] = useLoad(() => api.get<Finding[]>(`/api/audit/years/${year}/findings`), [year])
  const [entries] = useLoad(() => api.get<Entry[]>(`/api/cash/entries?year=${year}`), [year])
  const [receipts] = useLoad(() => api.get<ReceiptRef[]>(`/api/audit/years/${year}/receipts`), [year])
  const [report, , loadReport] = useLoad(() => api.get<Report | undefined>(`/api/audit/years/${year}/report`), [year])
  const [loaded, overviewError, reloadOverview] = useLoad(() => api.get<Overview>(`/api/audit/years/${year}/overview`), [year])
  // Nothing of the year shown before, and no forms until it is known that this auditor may use them.
  const overview = loaded?.year === year ? loaded : null
  const canAudit = isAuditor && overview !== null && !overview.writeRefusal
  const reloadReport = () => { loadReport(); reloadOverview() }
  const [text, setText] = useState('')
  const [entryId, setEntryId] = useState('')
  const [run, actionError, busy] = useAction(() => { setText(''); setEntryId(''); reload() })
  const [fileError, setFileError] = useState<string | null>(null)
  const open = (findings ?? []).filter(f => f.status === 'Open').length

  return (
    <>
      <Card title={`Rechnungsprüfung ${year}`} actions={<input type="number" className="short" value={year} onChange={e => setYear(+e.target.value)} />}>
        {overview && <dl className="facts">
          <dt>Rechnungsprüfer/innen</dt><dd>{overview.auditors.join(', ') || 'keine Funktionsperiode für dieses Jahr erfasst'}</dd>
          <dt>Jahresabschluss bis</dt><dd>{date(overview.statementDue)} {overview.statementOn ? <Badge tone="ok">abgeschlossen am {date(overview.statementOn)}</Badge> : overview.statementOverdue && <Badge tone="bad">überfällig</Badge>}</dd>
          <dt>Prüfung bis</dt><dd>{date(overview.auditDue)} {overview.auditedOn ? <Badge tone={overview.reportNote ? 'warn' : 'ok'}>geprüft am {date(overview.auditedOn)}</Badge> : overview.auditOverdue && <Badge tone="bad">überfällig</Badge>}</dd>
        </dl>}
        {overview?.reportNote && <div className="warning">{overview.reportNote}</div>}
        {overview && <p className="muted">Fristen laut Vereinsgesetz: Jahresabschluss fünf Monate nach Jahresende, Prüfung vier Monate nach dem Abschluss.</p>}
        {findings && <p className="muted">{findings.length} Befund(e), davon {open} offen. Abgeschlossene Jahre bleiben für Buchungen gesperrt; Befunde und Bericht sind weiterhin möglich.</p>}
        <div className="row">
          <button className="secondary" onClick={() => openFile(`/api/cash/years/${year}/statement.pdf`).catch(e => setFileError(String(e.message ?? e)))}>Einnahmen-Ausgaben-Rechnung (PDF)</button>
          <button className="secondary" onClick={() => download(`/api/cash/years/${year}/export.csv`, `kassabuch-${year}.csv`).catch(e => setFileError(String(e.message ?? e)))}>Kassabuch (CSV)</button>
          {report && <button className="secondary" onClick={() => openFile(`/api/audit/years/${year}/report.pdf`).catch(e => setFileError(String(e.message ?? e)))}>Prüfbericht (PDF)</button>}
        </div>
        <ErrorBox error={fileError ?? error ?? overviewError} />
      </Card>

      {findings && <>
      {isAuditor && overview?.writeRefusal && <Card title="Nur Ansicht"><p className="notice-line">{overview.writeRefusal}</p></Card>}

      {canAudit && <Card title="Befund erfassen">
        <Field label="Befund"><textarea value={text} onChange={e => setText(e.target.value)} /></Field>
        <Field label="Betrifft Buchung (optional)">
          <select value={entryId} onChange={e => setEntryId(e.target.value)}>
            <option value="">–</option>
            {(entries ?? []).map(e => <option key={e.id} value={e.id}>{date(e.date)} · {eur(e.amount)} · {e.category} · {e.counterparty ?? ''} {e.text}</option>)}
          </select>
        </Field>
        <button disabled={busy || !text.trim()} onClick={() => run(() => api.post(`/api/audit/years/${year}/findings`, { text, cashEntryId: entryId || null }))}>Befund speichern</button>
        <ErrorBox error={actionError} />
      </Card>}

      <Card title="Prüfbefunde">
        {findings.length === 0 && <p className="muted">Keine Befunde.</p>}
        {findings.map(f => <FindingItem key={f.id} f={f} canAudit={canAudit} canAnswer={canAnswer} onDone={reload} />)}
      </Card>

      <ReportCard key={`${year}-${report?.date ?? ''}`} year={year} report={report ?? null} auditors={overview?.auditors ?? []} yearClosed={overview?.statementOn != null} note={overview?.reportNote ?? null} canAudit={canAudit} onDone={reloadReport} />

      {(receipts ?? []).length > 0 && <Card title="Belege des Jahres">
        <table><tbody>{receipts!.map(r => <tr key={r.id}>
          <td>{date(r.date)}</td><td>{eur(r.amount)}</td><td>{r.supplier}<br /><span className="muted">{r.category}</span></td>
          <td className="wrap"><button className="link" onClick={() => openFile(`/api/audit/receipts/${r.id}/file`).catch(e => setFileError(String(e.message ?? e)))}>{r.filedName?.split('/').pop() ?? r.originalFileName}</button></td>
        </tr>)}</tbody></table>
      </Card>}
      </>}

      <AuditLogCheck />
    </>
  )
}

/** Verifies the hash chain of the whole audit log, only on request because it reads every entry. */
function AuditLogCheck() {
  const [result, setResult] = useState<{ firstBroken: number | null; appendOnly: boolean | null; at: string } | null>(null)
  const [run, error, busy] = useAction()
  return (
    <Card title="Änderungsprotokoll">
      <p className="muted">Die App protokolliert jede Änderung an Personen- und Finanzdaten. Die Prüfung zeigt, ob gespeicherte Einträge nachträglich verändert wurden. Sie gilt für das ganze Protokoll, nicht nur für das gewählte Jahr.</p>
      <button className="secondary" disabled={busy} onClick={() => run(async () => {
        setResult(null)
        const r = await api.get<{ firstBroken: number | null; appendOnly: boolean | null }>('/api/audit/verify')
        setResult({ firstBroken: r.firstBroken, appendOnly: r.appendOnly, at: new Date().toLocaleString('de-AT', { dateStyle: 'medium', timeStyle: 'short' }) })
      })}>{busy ? 'Wird geprüft …' : 'Änderungsprotokoll prüfen'}</button>
      <div role="status">
        {result && result.firstBroken === null && <p><Badge tone="ok">unverändert</Badge> geprüft am {result.at}</p>}
        {result?.appendOnly === true && <p className="muted">Die App selbst kann Einträge nur hinzufügen, nicht ändern oder löschen.</p>}
        {result?.appendOnly === false && <p className="muted">Das Datenbankkonto der App ist nicht auf das Hinzufügen von Einträgen beschränkt. Die Person, die den Server betreut, kann das einrichten.</p>}
      </div>
      {result && result.firstBroken !== null && <div className="error" role="alert">
        <b>Achtung: Das Änderungsprotokoll stimmt ab Eintrag Nr. {result.firstBroken} nicht mehr</b> (geprüft am {result.at}).
        Einträge wurden verändert oder gelöscht. Bitte nichts löschen oder zurücksetzen, sondern das Präsidium und die Person verständigen,
        die den Server betreut. Sie soll die Datenbank sichern und mit einer älteren Sicherung vergleichen. Den Vorfall im Prüfbericht festhalten.
      </div>}
      <ErrorBox error={error} />
    </Card>
  )
}

function FindingItem({ f, canAudit, canAnswer, onDone }: { f: Finding; canAudit: boolean; canAnswer: boolean; onDone: () => void }) {
  const [edit, setEdit] = useState<string | null>(null)
  const [answer, setAnswer] = useState(f.response ?? '')
  const [run, error, busy] = useAction(() => { setEdit(null); onDone() })
  const resolved = f.status === 'Resolved'
  return (
    <div style={{ borderBottom: '1px solid var(--line)', padding: '.6rem 0' }}>
      <div className="row">
        {resolved ? <Badge tone="ok">erledigt</Badge> : <Badge tone="warn">offen</Badge>}
        <span className="muted">{f.createdBy}, {date(f.createdAt)}</span>
      </div>
      {f.entry && <p className="muted">Buchung {date(f.entry.date)} · {eur(f.entry.amount)} · {f.entry.category} · {f.entry.counterparty} {f.entry.text}</p>}
      {edit === null ? <p style={pre}>{f.text}</p>
        : <><textarea value={edit} onChange={e => setEdit(e.target.value)} />
          <button className="secondary" disabled={busy || !edit.trim()} onClick={() => run(() => api.put(`/api/audit/findings/${f.id}`, { text: edit, cashEntryId: f.cashEntryId }))}>Speichern</button>
          <button className="link" onClick={() => setEdit(null)}>Abbrechen</button></>}
      {f.response && <blockquote style={{ margin: '.4rem 0 .4rem 1rem' }}><b>Stellungnahme</b> ({f.respondedBy}{f.respondedAt ? `, ${date(f.respondedAt)}` : ''}):<br /><span style={pre}>{f.response}</span></blockquote>}
      {canAnswer && !resolved && <div className="row">
        <Field label="Stellungnahme"><textarea value={answer} onChange={e => setAnswer(e.target.value)} /></Field>
        <button className="secondary" disabled={busy || !answer.trim()} onClick={() => run(() => api.post(`/api/audit/findings/${f.id}/respond`, { response: answer }))}>Antworten</button>
      </div>}
      {canAudit && <div className="row">
        {!resolved && edit === null && <button className="secondary" onClick={() => setEdit(f.text)}>Bearbeiten</button>}
        {resolved
          ? <button className="secondary" disabled={busy} onClick={() => run(() => api.post(`/api/audit/findings/${f.id}/reopen`))}>Wieder öffnen</button>
          : <button className="secondary" disabled={busy} onClick={() => run(() => api.post(`/api/audit/findings/${f.id}/resolve`))}>Als erledigt markieren</button>}
      </div>}
      <ErrorBox error={error} />
    </div>
  )
}

function ReportCard({ year, report, auditors, yearClosed, note, canAudit, onDone }: { year: number; report: Report | null; auditors: string[]; yearClosed: boolean; note: string | null; canAudit: boolean; onDone: () => void }) {
  const [r, setR] = useState({
    date: report?.date ?? today(), result: report?.result ?? '',
    recommendation: report?.recommendation ?? 'Recommended', remarks: report?.remarks ?? '', refreshAuditors: false,
  })
  const [run, error, busy] = useAction(onDone)
  const current = auditors.join(', ')

  if (!canAudit)
    return (
      <Card title={`Prüfbericht ${year}`}>
        {note && <div className="warning">{note}</div>}
        {!report ? <p className="muted">Noch kein Prüfbericht.</p> : <dl className="facts">
          <dt>Prüfdatum</dt><dd>{date(report.date)}</dd>
          <dt>Rechnungsprüfer/innen</dt><dd>{report.auditors}</dd>
          <dt>Ergebnis</dt><dd style={pre}>{report.result}</dd>
          <dt>Empfehlung</dt><dd>{report.recommendation === 'Recommended' ? 'Entlastung empfohlen' : 'Entlastung nicht empfohlen'}</dd>
          {report.remarks && <><dt>Anmerkungen</dt><dd style={pre}>{report.remarks}</dd></>}
        </dl>}
      </Card>
    )

  return (
    <Card title={`Prüfbericht ${year}`}>
      <div className="grid2">
        <Field label="Prüfdatum"><input type="date" value={r.date} max={today()} onChange={e => setR({ ...r, date: e.target.value })} /></Field>
        <div className="field"><span>Rechnungsprüfer/innen (aus den Funktionsperioden)</span>{(report && !r.refreshAuditors ? report.auditors : current) || 'keine erfasst'}</div>
      </div>
      {report && current !== '' && current !== report.auditors && <label className="check"><input type="checkbox" checked={r.refreshAuditors} onChange={e => setR({ ...r, refreshAuditors: e.target.checked })} />
        Namen aus den aktuellen Funktionsperioden übernehmen: {current}</label>}
      <Field label="Prüfergebnis"><textarea value={r.result} onChange={e => setR({ ...r, result: e.target.value })} /></Field>
      <Field label="Empfehlung an die Generalversammlung">
        <select value={r.recommendation} onChange={e => setR({ ...r, recommendation: e.target.value as Report['recommendation'] })}>
          <option value="Recommended">Entlastung empfohlen</option>
          <option value="NotRecommended">Entlastung nicht empfohlen</option>
        </select>
      </Field>
      <p className="muted">Das ist nur eine Empfehlung. Über die Entlastung entscheidet die Generalversammlung.</p>
      <Field label="Anmerkungen (optional)"><textarea value={r.remarks} onChange={e => setR({ ...r, remarks: e.target.value })} /></Field>
      {!yearClosed && <div className="warning"><b>Achtung:</b> Das Rechnungsjahr {year} ist noch nicht abgeschlossen. Du kannst den Bericht trotzdem speichern.
        Buchungen und Summen können sich danach noch ändern; der Bericht und sein PDF weisen darauf hin. Nach dem Abschluss bitte durchsehen und neu speichern.</div>}
      {yearClosed && note && <div className="warning">{note}</div>}
      <button disabled={busy || (!report && !current) || !r.result.trim()} onClick={() => run(() => api.put(`/api/audit/years/${year}/report`, { ...r, remarks: r.remarks || null }))}>
        {report ? 'Prüfbericht aktualisieren' : 'Prüfbericht speichern'}</button>
      <ErrorBox error={error} />
    </Card>
  )
}
