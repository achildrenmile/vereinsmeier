import { useState } from 'react'
import { api, date, openFile } from '../api'
import { Badge, Card, ErrorBox, Field, useAction, useLoad } from '../ui'
import type { Member } from '../pages/Members'
import { ResolutionTasks } from '../tasks/Panels'
import { LinkPicker } from './shared'
import { bodyLabel, isEnding, outcomeText, type ResolutionDetail } from './model'

type Filter = { q: string; year: string; body: string; memberId: string }

const query = (f: Filter) => {
  const p = new URLSearchParams()
  if (f.q.trim()) p.set('q', f.q.trim())
  if (f.year) p.set('year', f.year)
  if (f.body) p.set('body', f.body)
  if (f.memberId) p.set('memberId', f.memberId)
  return p.toString()
}

/** Searchable resolution register with PDF export of the selection and of single resolutions (UC-B-03). */
export default function ResolutionRegister({ version }: { version: number }) {
  const [f, setF] = useState<Filter>({ q: '', year: '', body: '', memberId: '' })
  const [applied, setApplied] = useState<Filter>(f)
  const qs = query(applied)
  const [list, error, reload] = useLoad(() => api.get<ResolutionDetail[]>(`/api/resolutions/search?${qs}`), [qs, version])
  const [members] = useLoad(() => api.get<Member[]>('/api/members'))
  const [open, setOpen] = useState<string | null>(null)
  const [run, pdfError] = useAction()

  return (
    <Card title="Beschlussregister" actions={
      <button className="secondary" onClick={() => run(() => openFile(`/api/resolutions/export.pdf?${qs}`))}>PDF{qs ? ' (Auswahl)' : ''}</button>}>
      <form className="row" onSubmit={e => { e.preventDefault(); setApplied(f) }}>
        <Field label="Suche"><input value={f.q} placeholder="Text oder Nr. (P-2026-001)" onChange={e => setF({ ...f, q: e.target.value })} /></Field>
        <Field label="Jahr"><input type="number" value={f.year} onChange={e => setF({ ...f, year: e.target.value })} style={{ maxWidth: '6rem' }} /></Field>
        <Field label="Organ"><select value={f.body} onChange={e => setF({ ...f, body: e.target.value })}>
          <option value="">alle</option><option value="Praesidium">Präsidium</option><option value="GeneralAssembly">Generalversammlung</option></select></Field>
        <Field label="Mitglied"><select value={f.memberId} onChange={e => setF({ ...f, memberId: e.target.value })}>
          <option value="">alle</option>
          {(members ?? []).map(m => <option key={m.id} value={m.id}>{m.firstName} {m.lastName}</option>)}</select></Field>
        <button type="submit">Suchen</button>
        {qs && <button type="button" className="link" onClick={() => { const empty = { q: '', year: '', body: '', memberId: '' }; setF(empty); setApplied(empty) }}>Zurücksetzen</button>}
      </form>
      <ErrorBox error={error ?? pdfError} />
      <table>
        <thead><tr><th>Nr.</th><th className="hide-sm">Datum</th><th>Titel</th><th className="hide-sm">Stimmen</th><th className="hide-sm">Ergebnis</th></tr></thead>
        <tbody>{(list ?? []).map(r => (
          <RegisterRow key={r.id} r={r} open={open === r.id} onToggle={() => setOpen(open === r.id ? null : r.id)} onChanged={reload} />
        ))}</tbody>
      </table>
      {list && list.length === 0 && <p className="muted">Keine Beschlüsse gefunden.</p>}
      {list?.some(r => r.castingVoteUsed) && <p className="muted">(D) = bei Gleichstand hat der Präsident entschieden (Dirimierung).</p>}
    </Card>
  )
}

function RegisterRow({ r, open, onToggle, onChanged }: { r: ResolutionDetail; open: boolean; onToggle: () => void; onChanged: () => void }) {
  const outcome = <Badge tone={r.outcome === 'Adopted' ? 'ok' : 'bad'}>{outcomeText(r.outcome)}</Badge>
  return <>
    <tr className="clickable" onClick={onToggle}>
      <td>{r.label}<div className="only-sm muted">{date(r.date)}</div><div className="only-sm">{outcome}</div></td><td className="hide-sm">{date(r.date)}</td>
      <td className="wrap">{r.title}{r.circularId && <span className="muted"> (Umlauf)</span>}{r.withoutMeetingReason && <> <Badge tone="warn">ohne Sitzung erfasst</Badge></>}{r.historic && <div><Badge tone="neutral">übernommen</Badge></div>}{r.requirement && <div className="muted">{r.requirement}</div>}{r.quorumNote && <div><Badge tone="warn">Beschlussfähigkeit prüfen</Badge></div>}</td>
      <td className="hide-sm">{r.historic ? '–' : <>{r.yes}/{r.no}/{r.abstain}{r.castingVoteUsed && ' (D)'}</>}</td>
      <td className="hide-sm">{outcome}</td>
    </tr>
    {open && <tr><td colSpan={5} className="wrap"><ResolutionDetails r={r} onChanged={onChanged} /></td></tr>}
  </>
}

function ResolutionDetails({ r, onChanged }: { r: ResolutionDetail; onChanged: () => void }) {
  const [edit, setEdit] = useState(false)
  const [links, setLinks] = useState({ members: r.members.map(x => x.id), cashEntries: r.cashEntries.map(x => x.id) })
  const [run, error, busy] = useAction(() => { setEdit(false); onChanged() })
  return (
    <div className="detail">
      <dl className="facts">
        <dt>Organ</dt><dd>{bodyLabel(r.body)}, {date(r.date)}{r.historic && ' (Originaldatum)'}</dd>
        {r.enteredLaterOn && <><dt>Eingetragen</dt><dd>am {date(r.enteredLaterOn)}, nach der Sitzung</dd></>}
        {r.historic && <><dt>Übernommen</dt><dd>eingetragen am {date(r.enteredAt)} von {r.enteredBy}{r.originalNumber && `, Nummer auf dem Papier: ${r.originalNumber}`}</dd></>}
        {!r.historic && <><dt>Stimmen</dt><dd>Ja {r.yes}, Nein {r.no}, Enthaltung {r.abstain}{r.castingVoteUsed && ' – bei Gleichstand hat der Präsident entschieden (Dirimierung)'}</dd></>}
        {r.requirement && <><dt>Art</dt><dd>{r.requirement}</dd></>}
        {r.withoutMeetingReason && <><dt>Ohne Sitzung erfasst</dt><dd>{r.withoutMeetingReason}</dd></>}
        {r.requiresAllPraesidium && <><dt>Erfordernis</dt><dd>Statuten § 15.3 – Zustimmung aller nicht befangenen Präsidiumsmitglieder</dd></>}
        {r.conflicted.length > 0 && <><dt>Befangen</dt><dd>{r.conflicted.map(x => x.label).join(', ')}</dd></>}
        {r.members.length > 0 && <><dt>Mitglieder</dt><dd>{r.members.map(x => x.label).join(', ')}</dd></>}
        {r.cashEntries.length > 0 && <><dt>Buchungen</dt><dd>{r.cashEntries.map(x => <div key={x.id}>{x.label}</div>)}</dd></>}
      </dl>
      {r.quorumNote && <p className="warning">Hinweis zur Beschlussfähigkeit: {r.quorumNote}</p>}
      {r.text && <p className="pre">{r.text}</p>}
      {r.endingReasons.map(x => <div key={x.memberId}><p className="muted">Begründung ({x.member}), nur für das Präsidium sichtbar:</p><p className="pre">{x.text}</p></div>)}
      {edit && <LinkPicker membersFixed={isEnding(r.kind)} members={links.members} cashEntries={links.cashEntries} onChange={(members, cashEntries) => setLinks({ members, cashEntries })} />}
      <ErrorBox error={error} />
      <div className="row">
        <button className="secondary" onClick={() => run(() => openFile(`/api/resolutions/${r.id}/pdf`))}>PDF</button>
        {r.scanId && <button className="secondary" onClick={() => run(() => openFile(`/api/archive/scans/${r.scanId}/file`))}>Scan ansehen</button>}
        {!edit && <button className="link" onClick={() => setEdit(true)}>Verknüpfungen bearbeiten</button>}
        {edit && <button disabled={busy} onClick={() => run(() => api.put(`/api/resolutions/${r.id}/links`, { memberIds: links.members, cashEntryIds: links.cashEntries }))}>Verknüpfungen speichern</button>}
      </div>
      {!r.historic && <ResolutionTasks resolutionId={r.id} adopted={r.outcome === 'Adopted'} />}
    </div>
  )
}
