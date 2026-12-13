import { useEffect, useState } from 'react'
import { api, date, openFile } from '../api'
import { typePlural, typeShort, type MemberTypeInfo } from '../memberTypes'
import { Badge, ErrorBox, Field, useAction, useLoad } from '../ui'
import { StatutesFlag } from '../offices/Panels'
import { ConflictPicker } from './shared'
import { outcomeText, type ResolutionDetail } from './model'

type Motion = { id: string; title: string; text: string; submittedAt: string }
type MeetingDetail = {
  meeting: { id: string; body: string; minutes: string | null; closedAt: string | null }
  motionDeadline: string | null
  present: { id: string; name: string; type: string; canVote: boolean; function: string | null }[]
  resolutions: ResolutionDetail[]
  motions: Motion[]
}

const time = (s: string) => new Date(s).toLocaleString('de-AT', { dateStyle: 'medium', timeStyle: 'short' })

/** True from the start of the meeting on, also while the page stays open. */
export function useStarted(startsAt: string) {
  const start = new Date(startsAt).getTime()
  const [started, setStarted] = useState(() => Date.now() >= start)
  useEffect(() => {
    if (started) return
    const timer = setInterval(() => { if (Date.now() >= start) setStarted(true) }, 1000)
    return () => clearInterval(timer)
  }, [start, started])
  return started
}

/** Says why a button is disabled before the meeting. */
export const NotStarted = ({ startsAt, what }: { startsAt: string; what: string }) => (
  <p className="notice-line">{what} erst ab dem Beginn der Sitzung möglich ({time(startsAt)} Uhr).</p>
)

/** Resolution in a meeting with conflicts of interest and the Präsident's casting vote on a tie. */
export function MeetingResolutionForm({ meetingId, startsAt, body, votingTypes, onSaved }: { meetingId: string; startsAt: string; body: string; votingTypes: string[] | null; onSaved: () => void }) {
  const empty = { title: '', text: '', yes: 0, no: 0, abstain: 0, all: false, chair: '', conflicted: [] as string[], statutes: false }
  const [r, setR] = useState(empty)
  const [run, error, busy] = useAction(() => { setR(empty); onSaved() })
  const started = useStarted(startsAt)
  const tie = r.yes === r.no && r.yes > 0
  const praesidium = body === 'Praesidium'
  const [types] = useLoad(() => api.get<MemberTypeInfo[]>('/api/member-types'))
  // Fixed for the meeting since its first resolution, otherwise from the settings.
  const voting = (votingTypes ?? (types ?? []).filter(t => t.canVote).map(t => t.type)).map(typePlural).join(', ')
  return (
    <>
      <h3>Beschluss</h3>
      <Field label="Titel"><input value={r.title} onChange={e => setR({ ...r, title: e.target.value })} /></Field>
      <Field label="Wortlaut"><textarea rows={3} value={r.text} onChange={e => setR({ ...r, text: e.target.value })} /></Field>
      <div className="grid3">
        <Field label="Ja"><input type="number" min={0} value={r.yes} onChange={e => setR({ ...r, yes: +e.target.value })} /></Field>
        <Field label="Nein"><input type="number" min={0} value={r.no} onChange={e => setR({ ...r, no: +e.target.value })} /></Field>
        <Field label="Enthaltung"><input type="number" min={0} value={r.abstain} onChange={e => setR({ ...r, abstain: +e.target.value })} /></Field>
      </div>
      {tie && <Field label="Stimme des Präsidenten bei Gleichstand (Dirimierung: seine Stimme entscheidet; entfällt, wenn er befangen ist)">
        <select value={r.chair} onChange={e => setR({ ...r, chair: e.target.value })}>
          <option value="">–</option><option value="yes">Ja</option><option value="no">Nein</option></select></Field>}
      {praesidium && <>
        <label className="check"><input type="checkbox" checked={r.all} onChange={e => setR({ ...r, all: e.target.checked })} />
          Geschäft mit einem Präsidiumsmitglied (Statuten § 15.3: Zustimmung aller nicht befangenen Mitglieder nötig)</label>
        <ConflictPicker value={r.conflicted} onChange={ids => setR({ ...r, conflicted: ids })} />
      </>}
      {!praesidium && <StatutesFlag checked={r.statutes} onChange={statutes => setR({ ...r, statutes })} />}
      {!praesidium && <p className="muted">Stimmberechtigt sind nur Anwesende, deren Mitgliedsart zu Beginn der Sitzung ein Stimmrecht hatte{voting && ` (${voting})`}.</p>}
      <ErrorBox error={error} />
      {!started && <NotStarted startsAt={startsAt} what="Beschlüsse sind" />}
      <button disabled={busy || !started || !r.title} onClick={() => run(() => api.post(`/api/meetings/${meetingId}/resolutions`, {
        title: r.title, text: r.text, yes: r.yes, no: r.no, abstain: r.abstain,
        chairVotedYes: tie && r.chair ? r.chair === 'yes' : null, requiresAllPraesidium: r.all, conflictedMemberIds: r.conflicted, changesStatutes: r.statutes,
      }))}>Beschluss speichern</button>
    </>
  )
}

/** Attendance list, motions, resolutions of the meeting, minutes draft and PDF (UC-B-01, UC-B-04). */
export function MeetingRecord({ meetingId, startsAt, version, onClosed }: { meetingId: string; startsAt: string; version: number; onClosed: () => void }) {
  const [d, loadError, reload] = useLoad(() => api.get<MeetingDetail>(`/api/meetings/${meetingId}/detail`), [meetingId, version])
  const started = useStarted(startsAt)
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
        <p>{d.present.map(p => {
          const about = [p.function, ga && typeShort(p.type), ga && !p.canVote && 'ohne Stimme'].filter(Boolean)
          return p.name + (about.length ? ` (${about.join(', ')})` : '')
        }).join(', ')}</p>}
      {ga && <>
        <h3>Anträge</h3>
        {d.motionDeadline && <p className="muted">Antragsfrist bis {new Date(d.motionDeadline).toLocaleString('de-AT', { dateStyle: 'medium', timeStyle: 'short' })}</p>}
        {d.motions.length === 0 ? <p className="muted">Keine Anträge eingelangt.</p> :
          <ul>{d.motions.map(m => <li key={m.id}><b>{m.title}</b> <span className="muted">({date(m.submittedAt)})</span>{m.text && <div>{m.text}</div>}</li>)}</ul>}
      </>}
      <h3>Beschlüsse dieser Sitzung</h3>
      {d.resolutions.length === 0 ? <p className="muted">Noch keine.</p> :
        <ul>{d.resolutions.map(r => <li key={r.id}>{r.label} {r.title} <Badge tone={r.outcome === 'Adopted' ? 'ok' : 'bad'}>{outcomeText(r.outcome)}</Badge>
          <span className="muted"> {r.yes}/{r.no}/{r.abstain}{r.castingVoteUsed && ' (D: Präsident entschied bei Gleichstand)'}{r.conflicted.length > 0 && `, befangen: ${r.conflicted.map(x => x.label).join(', ')}`}</span></li>)}</ul>}
      <h3>Protokoll</h3>
      {closed ? <p className="pre">{d.meeting.minutes}</p> :
        <textarea rows={8} value={text} onChange={e => setMinutes(e.target.value)} />}
      <ErrorBox error={error} />
      {!closed && !started && <NotStarted startsAt={startsAt} what="Der Abschluss ist" />}
      <div className="row">
        {!closed && <button className="secondary" disabled={busy} onClick={() => run(() => api.put(`/api/meetings/${meetingId}/minutes`, { minutes: text }))}>Entwurf speichern</button>}
        <button className="secondary" disabled={busy} onClick={() => run(() => openFile(`/api/meetings/${meetingId}/minutes.pdf`))}>Protokoll als PDF</button>
        {!closed && <button disabled={busy || !started || !text.trim()} onClick={() => run(async () => { await api.post(`/api/meetings/${meetingId}/close`, { minutes: text }); onClosed() })}>Sitzung abschließen</button>}
      </div>
    </>
  )
}
