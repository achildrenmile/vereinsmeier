import { useEffect, useState } from 'react'
import { api, date, openFile } from '../api'
import { typePlural, typeShort, type MemberTypeInfo } from '../memberTypes'
import { Badge, ErrorBox, Field, useAction, useLoad } from '../ui'
import { StatutesWarning } from '../offices/Panels'
import { CastingVote, ConflictPicker } from './shared'
import { castingVoteProblem, isEnding, outcomeText, type Majorities, type NamedRef, type ResolutionDetail } from './model'

export type ArrearsSuggestion = { claimId: string; text: string; reason: string }
type MemberChoice = { id: string; number: number | null; firstName: string; lastName: string }

export type MeetingDetail = {
  meeting: { id: string; body: string; minutes: string | null; closedAt: string | null; presentMemberIds: string[] }
  present: { id: string; name: string; type: string; canVote: boolean; function: string | null }[]
  resolutions: ResolutionDetail[]
  agenda: string[]
  notInvited: (NamedRef & { mailFailed: boolean })[]
  /** Who can be marked as present: members on the day of the meeting, or the Präsidium of that day. */
  invitees: { id: string; name: string; type: string; function: string | null }[]
  chairFunction: string
  chairs: NamedRef[]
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

/** Open claims after the last reminder as agenda items (UC-F-03). Such an item stays connected with the claim. */
export function ArrearsSuggestions({ agenda, onAdd }: { agenda: string; onAdd: (s: ArrearsSuggestion) => void }) {
  const [list] = useLoad(() => api.get<ArrearsSuggestion[]>('/api/meetings/arrears-suggestions'))
  const lines = agenda.split('\n').map(l => l.trim())
  const open = (list ?? []).filter(s => !lines.includes(s.text))
  if (open.length === 0) return null
  return (
    <div className="notice">
      <p>Vorschläge für die Tagesordnung:</p>
      {open.map(s => <div key={s.claimId} className="choice">
        <div>{s.text}<br /><span className="muted">{s.reason}</span></div>
        <button type="button" className="secondary" onClick={() => onAdd(s)}>Übernehmen</button>
      </div>)}
    </div>
  )
}

/** Resolution in a meeting with conflicts of interest and the Präsident's casting vote on a tie. */
export function MeetingResolutionForm({ meetingId, startsAt, body, votingTypes, detail, onSaved }: { detail: MeetingDetail | null; meetingId: string; startsAt: string; body: string; votingTypes: string[] | null; onSaved: () => void }) {
  const empty = { kind: 'Ordinary', title: '', text: '', yes: 0, no: 0, abstain: 0, all: false, chair: '', conflicted: [] as string[], memberId: '' }
  const [r, setR] = useState(empty)
  const [run, error, busy] = useAction(() => { setR(empty); onSaved() })
  const started = useStarted(startsAt)
  const tie = r.yes === r.no && r.yes > 0 && (r.kind === 'Ordinary' || r.kind === 'ArrearsEnding')
  const praesidium = body === 'Praesidium'
  const castingVote = tie && !r.all && !!detail && castingVoteProblem(detail.chairs, r.conflicted, detail.meeting.presentMemberIds) === null
  const [types] = useLoad(() => api.get<MemberTypeInfo[]>('/api/member-types'))
  const [majorities] = useLoad(() => api.get<Majorities>('/api/majorities'))
  const ending = isEnding(r.kind)
  const [members] = useLoad(() => (praesidium ? api.get<MemberChoice[]>('/api/members?status=Active') : Promise.resolve([])), [praesidium])
  const suggestedTitle = (kind: string, memberId: string) => {
    const m = members?.find(x => x.id === memberId)
    return m && isEnding(kind) ? `${kind === 'Expulsion' ? 'Ausschluss' : 'Beendigung wegen Beitragsrückstand'}: ${m.firstName} ${m.lastName}` : ''
  }
  const choose = (kind: string, chosen: string) => {
    const memberId = isEnding(kind) ? chosen : ''
    // A title somebody typed stays; a suggested one must not name another member or kind.
    const title = !r.title || r.title === suggestedTitle(r.kind, r.memberId) ? suggestedTitle(kind, memberId) : r.title
    setR({ ...r, kind, memberId, title, chair: '', all: false })
  }
  // Fixed for the meeting since its first resolution, otherwise from the settings.
  const voting = (votingTypes ?? (types ?? []).filter(t => t.canVote).map(t => t.type)).map(typePlural).join(', ')
  return (
    <>
      <h3>Beschluss</h3>
      {!praesidium && <Field label="Art des Beschlusses"><select value={r.kind} onChange={e => setR({ ...r, kind: e.target.value, chair: '' })}>
        <option value="Ordinary">gewöhnlich (einfache Mehrheit)</option>
        <option value="StatuteChange">Statutenänderung ({majorities?.qualified} der gültigen Stimmen)</option>
        <option value="Dissolution">Auflösung des Vereins ({majorities?.qualified} der gültigen Stimmen)</option></select></Field>}
      {praesidium && <Field label="Art des Beschlusses"><select value={r.kind} onChange={e => choose(e.target.value, r.memberId)}>
        <option value="Ordinary">gewöhnlich (einfache Mehrheit)</option>
        <option value="ArrearsEnding">Beendigung wegen Beitragsrückstand</option>
        <option value="Expulsion">Ausschluss</option></select></Field>}
      {ending && <>
        <Field label="Betroffenes Mitglied"><select value={r.memberId} onChange={e => choose(r.kind, e.target.value)}>
          <option value="">bitte wählen</option>
          {(members ?? []).map(m => <option key={m.id} value={m.id}>{m.number ? `${m.number} ` : ''}{m.firstName} {m.lastName}</option>)}</select></Field>
        <p className="muted">Die betroffene Person stimmt nicht mit, auch wenn sie im Präsidium ist. {r.kind === 'Expulsion' && majorities?.unanimousExpulsion
          ? 'Der Ausschluss ist nur angenommen, wenn alle Anwesenden, die abstimmen dürfen, Ja sagen. Wer nicht da ist, wird nicht gebraucht. Die Statuten sagen nichts über Enthaltungen; hier gilt eine Enthaltung als nicht einstimmig. Es gibt keine Dirimierung.'
          : 'Es genügt die einfache Mehrheit.'} Die Begründung kommt erst beim Eintragen der Beendigung.</p>
        {r.kind === 'Expulsion' && majorities?.expulsionGround && <p className="notice-line">{majorities.expulsionGround}</p>}
        {r.kind === 'ArrearsEnding' && majorities && <p className="notice-line">Laut Statuten möglich ab {majorities.arrearsMonths} {majorities.arrearsMonths === 1 ? 'vollem Monat' : 'vollen Monaten'} Beitragsrückstand.</p>}
      </>}
      {r.kind !== 'Ordinary' && !ending && <p className="muted">Enthaltungen zählen nicht als gültige Stimmen. Es gibt keine Dirimierung.</p>}
      {r.kind === 'StatuteChange' && <StatutesWarning />}
      <Field label="Titel"><input value={r.title} onChange={e => setR({ ...r, title: e.target.value })} /></Field>
      <Field label="Wortlaut"><textarea rows={3} value={r.text} onChange={e => setR({ ...r, text: e.target.value })} /></Field>
      <div className="grid3">
        <Field label="Ja"><input type="number" min={0} value={r.yes} onChange={e => setR({ ...r, yes: +e.target.value })} /></Field>
        <Field label="Nein"><input type="number" min={0} value={r.no} onChange={e => setR({ ...r, no: +e.target.value })} /></Field>
        <Field label="Enthaltung"><input type="number" min={0} value={r.abstain} onChange={e => setR({ ...r, abstain: +e.target.value })} /></Field>
      </div>
      {tie && !r.all && <CastingVote chairs={detail?.chairs ?? null} chairFunction={detail?.chairFunction} present={detail?.meeting.presentMemberIds ?? null}
        conflicted={r.conflicted} value={r.chair} onChange={chair => setR({ ...r, chair })} />}
      {praesidium && <>
        {!ending && <label className="check"><input type="checkbox" checked={r.all} onChange={e => setR({ ...r, all: e.target.checked })} />
          Geschäft mit einem Präsidiumsmitglied (Statuten § 15.3: Zustimmung aller nicht befangenen Mitglieder nötig)</label>}
        <ConflictPicker value={r.conflicted} onChange={ids => setR({ ...r, conflicted: ids })} />
      </>}
      {!praesidium && <p className="muted">Stimmberechtigt sind nur Anwesende, deren Mitgliedsart zu Beginn der Sitzung ein Stimmrecht hatte{voting && ` (${voting})`}.</p>}
      <ErrorBox error={error} />
      {!started && <NotStarted startsAt={startsAt} what="Beschlüsse sind" />}
      <button disabled={busy || !started || !r.title || (ending && !r.memberId)} onClick={() => run(() => api.post(`/api/meetings/${meetingId}/resolutions`, {
        kind: r.kind, title: r.title, text: r.text, yes: r.yes, no: r.no, abstain: r.abstain,
        chairVotedYes: castingVote && r.chair ? r.chair === 'yes' : null, requiresAllPraesidium: r.all, conflictedMemberIds: r.conflicted, memberIds: ending ? [r.memberId] : [],
      }))}>Beschluss speichern</button>
    </>
  )
}

/** The resolution carries the day of the meeting, also when it is written down later. */
export const EnteredLater = ({ on }: { on: string | null }) => (on ? <span className="muted"> (eingetragen am {date(on)})</span> : null)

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
      {d.agenda.length > 0 && <><h3>Tagesordnung</h3><ol>{d.agenda.map((line, i) => <li key={i}>{line}</li>)}</ol></>}
      {!closed && d.notInvited.length > 0 && <div className="notice">
        <p>Für diese Mitglieder des Präsidiums ist keine Einladung vermerkt. Ohne Einladung an alle ist das Präsidium nicht beschlussfähig.</p>
        {d.notInvited.map(p => <div key={p.id} className="choice"><div>{p.label}{p.mailFailed && <> <Badge tone="bad">E-Mail fehlgeschlagen</Badge></>}</div>
          {p.mailFailed && !started && <button disabled={busy} onClick={() => run(() => api.post(`/api/meetings/${meetingId}/invite-again`, { memberIds: [p.id] }))}>Einladung noch einmal senden</button>}
          <button className="secondary" disabled={busy} onClick={() => run(() => api.post(`/api/meetings/${meetingId}/invited`, { memberIds: [p.id] }))}>Auf anderem Weg eingeladen</button></div>)}
        {!started && d.notInvited.some(p => p.mailFailed) && <p className="muted">Noch einmal gesendet wird nur an diese Person, an die Adresse, die jetzt beim Mitglied steht. Bitte prüfe sie vorher.</p>}
      </div>}
      <h3>Anwesenheitsliste ({d.present.length}{ga && `, davon ${d.present.filter(p => p.canVote).length} stimmberechtigt`})</h3>
      {d.present.length === 0 ? <p className="muted">Noch niemand erfasst.</p> :
        <p>{d.present.map(p => {
          const about = [p.function, ga && typeShort(p.type), ga && !p.canVote && 'ohne Stimme'].filter(Boolean)
          return p.name + (about.length ? ` (${about.join(', ')})` : '')
        }).join(', ')}</p>}
      <h3>Beschlüsse dieser Sitzung</h3>
      {d.resolutions.length === 0 ? <p className="muted">Noch keine.</p> :
        <ul>{d.resolutions.map(r => <li key={r.id}>{r.label} {r.title} <Badge tone={r.outcome === 'Adopted' ? 'ok' : 'bad'}>{outcomeText(r.outcome)}</Badge><EnteredLater on={r.enteredLaterOn} />
          <span className="muted"> {r.yes}/{r.no}/{r.abstain}{r.castingVoteUsed && ' (D: Präsident entschied bei Gleichstand)'}{r.conflicted.length > 0 && `, befangen: ${r.conflicted.map(x => x.label).join(', ')}`}{r.requirement && ` – ${r.requirement}`}</span>
          {r.quorumNote && <p className="warning">Hinweis zur Beschlussfähigkeit: {r.quorumNote}</p>}</li>)}</ul>}
      <h3>Protokoll</h3>
      {closed ? <p className="pre">{d.meeting.minutes}</p> :
        <textarea rows={8} aria-label="Protokoll" value={text} onChange={e => setMinutes(e.target.value)} />}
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
