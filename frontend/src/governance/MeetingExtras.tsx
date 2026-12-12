import { useState } from 'react'
import { api, openFile } from '../api'
import { typePlural, typeShort, type MemberTypeInfo } from '../memberTypes'
import { Badge, ErrorBox, Field, useAction, useLoad } from '../ui'
import { ConflictPicker } from './shared'
import { outcomeText, type Majorities, type ResolutionDetail } from './model'

type MeetingDetail = {
  meeting: { id: string; body: string; minutes: string | null; closedAt: string | null }
  present: { id: string; name: string; type: string; canVote: boolean; function: string | null }[]
  resolutions: ResolutionDetail[]
}

/** Resolution in a meeting with conflicts of interest and the Präsident's casting vote on a tie. */
export function MeetingResolutionForm({ meetingId, body, votingTypes, onSaved }: { meetingId: string; body: string; votingTypes: string[] | null; onSaved: () => void }) {
  const empty = { kind: 'Ordinary', title: '', text: '', yes: 0, no: 0, abstain: 0, all: false, chair: '', conflicted: [] as string[] }
  const [r, setR] = useState(empty)
  const [run, error, busy] = useAction(() => { setR(empty); onSaved() })
  const tie = r.yes === r.no && r.yes > 0 && r.kind === 'Ordinary'
  const praesidium = body === 'Praesidium'
  const [types] = useLoad(() => api.get<MemberTypeInfo[]>('/api/member-types'))
  const [majorities] = useLoad(() => api.get<Majorities>('/api/majorities'))
  // Fixed for the meeting since its first resolution, otherwise from the settings.
  const voting = (votingTypes ?? (types ?? []).filter(t => t.canVote).map(t => t.type)).map(typePlural).join(', ')
  return (
    <>
      <h3>Beschluss</h3>
      {!praesidium && <Field label="Art des Beschlusses"><select value={r.kind} onChange={e => setR({ ...r, kind: e.target.value, chair: '' })}>
        <option value="Ordinary">gewöhnlich (einfache Mehrheit)</option>
        <option value="StatuteChange">Statutenänderung ({majorities?.qualified} der gültigen Stimmen)</option>
        <option value="Dissolution">Auflösung des Vereins ({majorities?.qualified} der gültigen Stimmen)</option></select></Field>}
      {r.kind !== 'Ordinary' && <p className="muted">Enthaltungen zählen nicht als gültige Stimmen. Es gibt keine Dirimierung.</p>}
      <Field label="Titel"><input value={r.title} onChange={e => setR({ ...r, title: e.target.value })} /></Field>
      <Field label="Wortlaut"><textarea rows={3} value={r.text} onChange={e => setR({ ...r, text: e.target.value })} /></Field>
      <div className="grid3">
        <Field label="Ja"><input type="number" min={0} value={r.yes} onChange={e => setR({ ...r, yes: +e.target.value })} /></Field>
        <Field label="Nein"><input type="number" min={0} value={r.no} onChange={e => setR({ ...r, no: +e.target.value })} /></Field>
        <Field label="Enthaltung"><input type="number" min={0} value={r.abstain} onChange={e => setR({ ...r, abstain: +e.target.value })} /></Field>
      </div>
      {tie && <Field label="Stimme des Präsidenten (Dirimierung; entfällt, wenn er befangen ist)">
        <select value={r.chair} onChange={e => setR({ ...r, chair: e.target.value })}>
          <option value="">–</option><option value="yes">Ja</option><option value="no">Nein</option></select></Field>}
      {praesidium && <>
        <label className="check"><input type="checkbox" checked={r.all} onChange={e => setR({ ...r, all: e.target.checked })} />
          Geschäft mit einem Präsidiumsmitglied (§ 15.3: Zustimmung aller nicht befangenen Mitglieder nötig)</label>
        <ConflictPicker value={r.conflicted} onChange={ids => setR({ ...r, conflicted: ids })} />
      </>}
      {!praesidium && <p className="muted">Stimmberechtigt sind nur Anwesende, deren Mitgliedsart zu Beginn der Sitzung ein Stimmrecht hatte{voting && ` (${voting})`}.</p>}
      <ErrorBox error={error} />
      <button disabled={busy || !r.title} onClick={() => run(() => api.post(`/api/meetings/${meetingId}/resolutions`, {
        kind: r.kind, title: r.title, text: r.text, yes: r.yes, no: r.no, abstain: r.abstain,
        chairVotedYes: tie && r.chair ? r.chair === 'yes' : null, requiresAllPraesidium: r.all, conflictedMemberIds: r.conflicted,
      }))}>Beschluss speichern</button>
    </>
  )
}

/** Attendance list, motions, resolutions of the meeting, minutes draft and PDF (UC-B-01, UC-B-04). */
export function MeetingRecord({ meetingId, version, onClosed }: { meetingId: string; version: number; onClosed: () => void }) {
  const [d, loadError, reload] = useLoad(() => api.get<MeetingDetail>(`/api/meetings/${meetingId}/detail`), [meetingId, version])
  const [minutes, setMinutes] = useState<string | null>(null)
  const [run, error, busy] = useAction(reload)
  if (!d) return <ErrorBox error={loadError} />
  const closed = d.meeting.closedAt != null
  const text = minutes ?? d.meeting.minutes ?? ''
  const ga = d.meeting.body === 'GeneralAssembly'

  return (
    <>
      <h3>Anwesenheitsliste ({d.present.length}{ga && `, davon ${d.present.filter(p => p.canVote).length} stimmberechtigt`})</h3>
      {d.present.length === 0 ? <p className="muted">Noch niemand erfasst.</p> :
        <p>{d.present.map(p => p.name + (ga ? ` (${typeShort(p.type)}${p.canVote ? '' : ', ohne Stimme'})` : '')).join(', ')}</p>}
      <h3>Beschlüsse dieser Sitzung</h3>
      {d.resolutions.length === 0 ? <p className="muted">Noch keine.</p> :
        <ul>{d.resolutions.map(r => <li key={r.id}>{r.label} {r.title} <Badge tone={r.outcome === 'Adopted' ? 'ok' : 'bad'}>{outcomeText(r.outcome)}</Badge>
          <span className="muted"> {r.yes}/{r.no}/{r.abstain}{r.castingVoteUsed && ' (D)'}{r.conflicted.length > 0 && `, befangen: ${r.conflicted.map(x => x.label).join(', ')}`}{r.requirement && ` – ${r.requirement}`}</span></li>)}</ul>}
      <h3>Protokoll</h3>
      {closed ? <p className="pre">{d.meeting.minutes}</p> :
        <textarea rows={8} value={text} onChange={e => setMinutes(e.target.value)} />}
      <ErrorBox error={error} />
      <div className="row">
        {!closed && <button className="secondary" disabled={busy} onClick={() => run(() => api.put(`/api/meetings/${meetingId}/minutes`, { minutes: text }))}>Entwurf speichern</button>}
        <button className="secondary" disabled={busy} onClick={() => run(() => openFile(`/api/meetings/${meetingId}/minutes.pdf`))}>Protokoll als PDF</button>
        {!closed && <button disabled={busy || !text.trim()} onClick={() => run(async () => { await api.post(`/api/meetings/${meetingId}/close`, { minutes: text }); onClosed() })}>Sitzung abschließen</button>}
      </div>
    </>
  )
}
