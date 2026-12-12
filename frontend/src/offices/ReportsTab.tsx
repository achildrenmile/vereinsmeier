import { useState } from 'react'
import { api, date, openFile, today } from '../api'
import { Area, CopyText } from '../privacy/shared'
import { Badge, Card, ErrorBox, Field, useAction, useLoad } from '../ui'
import { channels, type Report, type ReportOverview } from './model'

/** Reports to the association authority: prepared here, sent by a person (UC-G-02). */
export default function ReportsTab() {
  const [data, error, reload] = useLoad(() => api.get<ReportOverview>('/api/authority-reports'))
  const [run, actionError, busy] = useAction(reload)
  if (!data) return <ErrorBox error={error} />
  const open = data.reports.filter(r => r.status === 'Open')
  const closed = data.reports.filter(r => r.status !== 'Open')

  return (
    <>
      <Card title="Meldungen an die Vereinsbehörde">
        <p>Neue Vertreter/innen und eine neue Zustellanschrift sind binnen vier Wochen zu melden (§ 14 VerG). Die App bereitet den Text vor und erinnert. Melden muss eine Person, außerhalb der App.</p>
        {data.registerNumberMissing && <p className="warning">Die ZVR-Zahl fehlt in den Einstellungen. Sie gehört in jede Meldung.</p>}
        {open.length === 0 && <p className="muted">Keine Meldung offen.</p>}
        {data.statutesCandidates.map(c => <div key={c.resolutionId} className="choice">
          <div>{c.label}<br /><span className="muted">Ändert dieser Beschluss die Statuten? Dann ist die Änderung anzuzeigen.</span></div>
          <button className="secondary" disabled={busy} onClick={() => run(() => api.post('/api/authority-reports', { kind: 'Statutes', resolutionId: c.resolutionId }))}>Meldung anlegen</button>
        </div>)}
        <ErrorBox error={actionError ?? error} />
      </Card>
      {open.map(r => <OpenReport key={r.id} r={r} months={data.detailMonths} onDone={reload} />)}
      <ServiceAddress key={data.serviceAddress?.updatedAt} current={data.serviceAddress} onDone={reload} />
      {closed.length > 0 && <details open>
        <summary>Erledigte Meldungen ({closed.length})</summary>
        {closed.map(r => <ClosedReport key={r.id} r={r} onDone={reload} />)}
      </details>}
    </>
  )
}

const heading = (r: Report) => r.title + (r.function ? ` (${r.function})` : '')

function OpenReport({ r, months, onDone }: { r: Report; months: number; onDone: () => void }) {
  const [mode, setMode] = useState<'text' | 'done' | 'not' | null>(null)
  const [text, setText] = useState('')
  const [d, setD] = useState({ birthPlace: r.birthPlace ?? '', birthDate: r.birthDate ?? '', address: r.address ?? '' })
  const [done, setDone] = useState({ reportedOn: today(), channel: '', confirmation: '', missingSupplied: false })
  const [reason, setReason] = useState('')
  const [saved, setSaved] = useState(false)
  const [run, error, busy] = useAction(() => { setMode(null); onDone() })
  const [load, loadError] = useAction()
  const changed = d.birthPlace !== (r.birthPlace ?? '') || d.birthDate !== (r.birthDate ?? '') || d.address !== (r.address ?? '')
  const set = (patch: Partial<typeof d>) => { setD({ ...d, ...patch }); setSaved(false); setMode(null) }
  const cancel = <button className="link" onClick={() => setMode(null)}>Abbrechen</button>

  return (
    <Card title={heading(r)} actions={r.overdue ? <Badge tone="bad">überfällig</Badge> : r.voluntary ? <Badge>freiwillig</Badge> : <Badge tone="warn">offen</Badge>}>
      {r.personName && <p><strong>{r.personName}</strong></p>}
      <dl className="facts">
        <dt>{r.kind === 'Departure' ? 'Ende der Funktion' : r.kind === 'ServiceAddress' ? 'Geändert am' : r.kind === 'Statutes' ? 'Beschlossen am' : 'Bestellt am'}</dt><dd>{date(r.eventOn)}</dd>
        {r.kind === 'Representative' && r.effectiveOn && <><dt>Vertretung ab</dt><dd>{date(r.effectiveOn)}</dd></>}
        {r.dueOn && <><dt>Zu melden bis</dt><dd><strong>{date(r.dueOn)}</strong></dd></>}
      </dl>
      {r.hints.map(h => <p key={h} className="warning">{h}</p>)}
      {r.kind === 'Representative' && <>
        <h3>Angaben für die Meldung</h3>
        <div className="grid2">
          <Field label="Geburtsort"><input maxLength={200} value={d.birthPlace} onChange={e => set({ birthPlace: e.target.value })} /></Field>
          <Field label={r.memberBirthDate ? `Geburtsdatum (leer = ${date(r.memberBirthDate)})` : 'Geburtsdatum'}><input type="date" max={today()} value={d.birthDate} onChange={e => set({ birthDate: e.target.value })} /></Field>
        </div>
        <Area label="Zustellanschrift" rows={2} value={d.address} onChange={v => set({ address: v })}
          hint={r.memberAddress ? `Leer = Adresse aus dem Mitgliedseintrag: ${r.memberAddress.split('\n').join(', ')}` : 'Im Mitgliedseintrag fehlt eine vollständige Adresse.'} />
        <p className="muted">Der Geburtsort wird nur für diese Meldung gefragt. Diese Angaben werden gelöscht, sobald die Meldung erledigt ist, {r.detailsDeletedOn ? <>spätestens am <strong>{date(r.detailsDeletedOn)}</strong></> : <>spätestens {months === 1 ? 'einen Monat' : `${months} Monate`} nach der Eingabe</>}, auch wenn die Meldung noch offen ist.</p>
        <button className="secondary" disabled={busy || !changed} onClick={() => run(async () => { await api.put(`/api/authority-reports/${r.id}/details`, { ...d, birthDate: d.birthDate || null }); setSaved(true) })}>Angaben speichern</button>
        {saved && !changed && <span role="status" className="ok"> Gespeichert.</span>}
      </>}
      {r.missing.length > 0 ? <p className="warning">Es fehlt noch: {r.missing.join(', ')}</p> : !changed && <p className="ok">Alle Angaben sind vorhanden.</p>}
      {changed && <p className="muted">Bitte zuerst die Angaben speichern.</p>}
      {!mode && <div className="row">
        <button className="secondary" disabled={changed} onClick={() => load(async () => { setText((await api.get<{ text: string }>(`/api/authority-reports/${r.id}/text`)).text); setMode('text') })}>Text anzeigen</button>
        <button className="secondary" disabled={changed} onClick={() => load(() => openFile(`/api/authority-reports/${r.id}/report.pdf`))}>PDF öffnen</button>
        <button disabled={changed} onClick={() => setMode('done')}>Als gemeldet eintragen</button>
        <button className="link" onClick={() => setMode('not')}>Keine Meldung nötig</button>
      </div>}
      {mode === 'text' && <><CopyText label="Text zum Kopieren" text={text} /><div className="row"><button className="link" onClick={() => setMode(null)}>Text schließen</button></div></>}
      {mode === 'done' && <>
        <div className="grid2">
          <Field label="Gemeldet am"><input type="date" min={r.eventOn} max={today()} value={done.reportedOn} onChange={e => setDone({ ...done, reportedOn: e.target.value })} /></Field>
          <Field label="Weg"><select value={done.channel} onChange={e => setDone({ ...done, channel: e.target.value })}>
            <option value="">bitte wählen</option>{Object.entries(channels).map(([k, v]) => <option key={k} value={k}>{v}</option>)}</select></Field>
          <Field label="Bestätigung, z. B. Geschäftszahl (optional)"><input maxLength={500} value={done.confirmation} onChange={e => setDone({ ...done, confirmation: e.target.value })} /></Field>
        </div>
        {r.missing.length > 0 && <label className="check"><input type="checkbox" checked={done.missingSupplied} onChange={e => setDone({ ...done, missingSupplied: e.target.checked })} />Die fehlenden Angaben ({r.missing.join(', ')}) wurden der Behörde direkt mitgeteilt.</label>}
        <div className="row"><button disabled={busy || !done.reportedOn || !done.channel || (r.missing.length > 0 && !done.missingSupplied)} onClick={() => run(() => api.post(`/api/authority-reports/${r.id}/done`, done))}>Meldung speichern</button>{cancel}</div>
      </>}
      {mode === 'not' && <>
        <Area label="Warum ist keine Meldung nötig?" rows={2} value={reason} onChange={setReason} />
        <div className="row"><button disabled={busy || !reason.trim()} onClick={() => run(() => api.post(`/api/authority-reports/${r.id}/not-needed`, { reason }))}>Ohne Meldung abschließen</button>{cancel}</div>
      </>}
      <ErrorBox error={error ?? loadError} />
    </Card>
  )
}

function ClosedReport({ r, onDone }: { r: Report; onDone: () => void }) {
  const [run, error, busy] = useAction(onDone)
  const [asking, setAsking] = useState(false)
  const [from, setFrom] = useState(today())
  return (
    <Card title={heading(r)} actions={<Badge tone={r.status === 'Done' ? 'ok' : 'neutral'}>{r.status === 'Done' ? 'gemeldet' : 'nicht nötig'}</Badge>}>
      <dl className="facts">
        {r.personName && <><dt>Person</dt><dd>{r.personName}</dd></>}
        {r.dueOn && <><dt>Frist</dt><dd>{date(r.dueOn)}</dd></>}
        {r.reportedOn && <><dt>Gemeldet</dt><dd>{date(r.reportedOn)}, {channels[r.channel ?? '']}{r.confirmation && `, ${r.confirmation}`}</dd></>}
        {r.noReportReason && <><dt>Begründung</dt><dd>{r.noReportReason}</dd></>}
        {r.closedAt && <><dt>Eingetragen</dt><dd>{date(r.closedAt)}, {r.closedBy}</dd></>}
        {r.statutesUsableFrom && <><dt>Statuten anwendbar ab</dt><dd>{date(r.statutesUsableFrom)}</dd></>}
      </dl>
      {r.hints.map(h => <p key={h} className="warning">{h}</p>)}
      {r.kind === 'Statutes' && r.status === 'Done' && !r.statutesUsableFrom && <>
        <Field label="Behörde hat es erlaubt oder die Wartefrist ist abgelaufen am"><input type="date" min={r.reportedOn ?? undefined} max={today()} value={from} onChange={e => setFrom(e.target.value)} /></Field>
        <button className="secondary" disabled={busy || !from} onClick={() => run(() => api.post(`/api/authority-reports/${r.id}/statutes-usable`, { from }))}>Statuten sind anwendbar</button>
      </>}
      {r.canReopen && (asking
        ? <><p>Die Meldung wieder öffnen? Gelöschte Angaben zur Person müssen neu eingegeben werden.</p>
          <div className="row"><button disabled={busy} onClick={() => run(() => api.post(`/api/authority-reports/${r.id}/reopen`))}>Wieder öffnen</button><button className="link" onClick={() => setAsking(false)}>Abbrechen</button></div></>
        : <button className="link" onClick={() => setAsking(true)}>Eintrag korrigieren</button>)}
      <ErrorBox error={error} />
    </Card>
  )
}

function ServiceAddress({ current, onDone }: { current: ReportOverview['serviceAddress']; onDone: () => void }) {
  const [editing, setEditing] = useState(false)
  const [f, setF] = useState({ address: '', validFrom: '', notReportedYet: false })
  const [run, error, busy] = useAction(onDone)
  const reported = current != null || f.notReportedYet
  return (
    <Card title="Zustellanschrift des Vereins" actions={!editing && <button className="secondary" onClick={() => setEditing(true)}>{current ? 'Ändern' : 'Eintragen'}</button>}>
      {current ? <p className="legal-text">{current.address}{current.validFrom && <><br /><span className="muted">gültig seit {date(current.validFrom)}</span></>}</p>
        : !editing && <p className="muted">Noch nicht eingetragen.</p>}
      {editing && <>
        <Area label="Neue Zustellanschrift" rows={3} value={f.address} onChange={v => setF({ ...f, address: v })} />
        <Field label={reported ? 'Gültig seit' : 'Gültig seit (leer = nicht bekannt)'}><input type="date" max={today()} value={f.validFrom} onChange={e => setF({ ...f, validFrom: e.target.value })} /></Field>
        {!current && <label className="check"><input type="checkbox" checked={f.notReportedYet} onChange={e => setF({ ...f, notReportedYet: e.target.checked })} />Die Vereinsbehörde kennt diese Anschrift noch nicht</label>}
        {reported && <p className="muted">Mit dem Speichern entsteht eine offene Meldung mit einer Frist von vier Wochen ab diesem Tag.</p>}
        <div className="row"><button disabled={busy || !f.address.trim() || (reported && !f.validFrom)} onClick={() => run(() => api.put('/api/authority-reports/service-address', { ...f, validFrom: f.validFrom || null }))}>Anschrift speichern</button>
          <button className="link" onClick={() => setEditing(false)}>Abbrechen</button></div>
        <ErrorBox error={error} />
      </>}
    </Card>
  )
}
