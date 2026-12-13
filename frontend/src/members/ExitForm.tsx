import { useState } from 'react'
import { api, date, today } from '../api'
import type { Majorities } from '../governance/model'
import { ErrorBox, Field, useAction, useLoad } from '../ui'

export type Resolution = { id: string; label: string; title: string; outcome: string; body: string; yes: number; no: number; abstain: number; meetingId: string | null; kind: string; memberIds: string[] }
type Facts = { facts: string; endingFrom: string | null; possible: boolean }

const kindOf: Record<string, string> = { Arrears: 'ArrearsEnding', Expelled: 'Expulsion' }

/** Shown at every field for a reason. */
export const ReasonHint = () => <p className="muted">Nur Tatsachen eintragen, keine Gesundheitsdaten und keine Beleidigungen. Das Mitglied bekommt diesen Text im Schreiben und in seiner Datenauskunft.</p>

/**
 * Exit and termination (UC-M-05). A suggestion only fills in the kind; the resolution is always chosen by a person.
 * For arrears and expulsion only resolutions from a Präsidium meeting that name this member can be chosen.
 */
export default function ExitForm({ memberId, resolutions, suggested, onDone }: { memberId: string; resolutions: Resolution[]; suggested: boolean; onDone: () => void }) {
  const [reason, setReason] = useState(suggested ? 'Arrears' : 'Voluntary')
  const [on, setOn] = useState(today())
  const [resolutionId, setResolutionId] = useState('')
  const [texts, setTexts] = useState<Record<string, string>>({})
  const [run, error, busy] = useAction(onDone)
  const kind = kindOf[reason]
  const [majorities] = useLoad(() => api.get<Majorities>('/api/majorities'))
  const [facts, factsError] = useLoad(() => (reason === 'Arrears' ? api.get<Facts>(`/api/members/${memberId}/arrears-facts`) : Promise.resolve(null)), [memberId, reason])
  const usable = resolutions.filter(r => r.outcome === 'Adopted' && r.body === 'Praesidium' && r.meetingId && r.memberIds.includes(memberId) && (r.kind === kind || r.kind === 'Ordinary'))
  const ground = texts[reason] ?? (reason === 'Arrears' ? facts?.facts ?? '' : '')
  const tooEarly = reason === 'Arrears' && facts != null && !facts.possible

  return (
    <>
      <h3>Austritt / Beendigung</h3>
      {suggested && <p className="warning">Vorschlag wegen Beitragsrückstand. Beendet wird nur mit einem Beschluss aus einer Präsidiumssitzung, den du hier auswählst.</p>}
      <div className="grid2">
        <Field label="Grund"><select value={reason} onChange={e => { setReason(e.target.value); setResolutionId('') }}>
          <option value="Voluntary">Austritt</option><option value="Arrears">Beendigung wegen Beitragsrückstand</option>
          <option value="Expelled">Ausschluss</option><option value="Deceased">verstorben</option></select></Field>
        <Field label="Datum"><input type="date" value={on} onChange={e => setOn(e.target.value)} /></Field>
      </div>
      {tooEarly && <p className="warning">{facts.endingFrom
        ? `Laut Statuten ist die Beendigung wegen Beitragsrückstand erst ab ${date(facts.endingFrom)} möglich.`
        : facts.facts ? 'Der Beitragsrückstand zählt noch nicht: Für die Vorschreibung ist keine Zustellung vermerkt.' : 'Dieses Mitglied hat keinen offenen Beitrag.'}</p>}
      {reason === 'Expelled' && majorities?.unanimousExpulsion && <p className="muted">Ein Ausschluss braucht einen einstimmigen Beschluss: Alle Anwesenden, die abstimmen dürfen, sagen Ja. Eine Enthaltung oder fehlende Stimme gilt nicht als einstimmig. Die betroffene Person stimmt nicht mit.</p>}
      {kind && !tooEarly && <>
        {usable.length > 0 ? <Field label="Beschluss"><select value={resolutionId} onChange={e => setResolutionId(e.target.value)}>
          <option value="">bitte wählen</option>
          {usable.map(r => <option key={r.id} value={r.id}>{r.label} {r.title} (Ja {r.yes}, Nein {r.no}, Enthaltung {r.abstain})</option>)}</select></Field>
          : <p className="muted">Dafür gibt es noch keinen angenommenen Beschluss aus einer Präsidiumssitzung, der dieses Mitglied nennt. Bitte zuerst unter „Sitzungen“ erfassen. Ein Umlaufbeschluss genügt nicht.</p>}
        {reason === 'Expelled' && majorities?.expulsionGround && <p className="notice-line">{majorities.expulsionGround}</p>}
        <Field label={reason === 'Expelled' ? 'Begründung: Welches Verhalten, und welcher Schaden oder welche Gefahr für den Verein?' : 'Begründung'}>
          <textarea rows={5} maxLength={4000} value={ground} onChange={e => setTexts({ ...texts, [reason]: e.target.value })} /></Field>
        <ReasonHint />
      </>}
      <button className="secondary" disabled={busy || !on || tooEarly || (!!kind && (!resolutionId || !ground.trim()))} onClick={() => run(() => api.post(`/api/members/${memberId}/exit`, {
        reason, date: on, resolutionId: kind ? resolutionId : null, ground: kind ? ground : null,
      }))}>{reason === 'Expelled' ? 'Ausschluss eintragen' : reason === 'Arrears' ? 'Beendigung eintragen' : 'Beenden'}</button>
      <ErrorBox error={error ?? factsError} />
    </>
  )
}
