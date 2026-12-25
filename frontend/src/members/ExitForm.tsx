import { useState } from 'react'
import { Link } from 'react-router-dom'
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
export default function ExitForm({ memberId, name, resolutions, suggested, planned, onDone }: { memberId: string; name: string; resolutions: Resolution[]; suggested: boolean; planned: string | null; onDone: () => void }) {
  const [reason, setReason] = useState(suggested ? 'Arrears' : planned ? '' : 'Voluntary')
  const [on, setOn] = useState(today())
  const [resolutionId, setResolutionId] = useState('')
  const [texts, setTexts] = useState<Record<string, string>>({})
  const [run, error, busy] = useAction(onDone)
  const [confirming, setConfirming] = useState(false)
  const kind = kindOf[reason]
  const [majorities] = useLoad(() => api.get<Majorities>('/api/majorities'))
  const [facts, factsError] = useLoad(() => (reason === 'Arrears' ? api.get<Facts>(`/api/members/${memberId}/arrears-facts`) : Promise.resolve(null)), [memberId, reason])
  const usable = resolutions.filter(r => r.outcome === 'Adopted' && r.body === 'Praesidium' && r.meetingId && r.memberIds.includes(memberId) && (r.kind === kind || r.kind === 'Ordinary'))
  const ground = texts[reason] ?? (reason === 'Arrears' ? facts?.facts ?? '' : '')
  const tooEarly = reason === 'Arrears' && facts != null && !facts.possible
  const later = reason === 'Voluntary' && on > today()
  // Only an exit of the member can wait for its date; the others take effect when they are entered.
  const future = !!reason && reason !== 'Voluntary' && on > today()
  const incomplete = !reason || !on || future || tooEarly || (!!kind && (!resolutionId || !ground.trim()))

  return (
    <>
      <h3>{planned ? 'Mitgliedschaft vorher beenden' : 'Austritt oder Beendigung'}</h3>
      <p className="muted">Austritt: das Mitglied tritt von sich aus aus. Beendigung: der Verein beendet die Mitgliedschaft.{planned && ' Ein anderes Austrittsdatum? Zieh den geplanten Austritt unten zurück und trag ihn neu ein.'}</p>
      {suggested && <p className="warning">Vorschlag wegen Beitragsrückstand. Beendet wird nur mit einem Beschluss aus einer Präsidiumssitzung, den du hier auswählst.</p>}
      <div className="grid2">
        <Field label="Grund"><select value={reason} onChange={e => { setReason(e.target.value); setResolutionId(''); setConfirming(false) }}>
          {planned ? <option value="">bitte wählen</option> : <option value="Voluntary">Austritt (das Mitglied tritt aus)</option>}<option value="Arrears">Beendigung wegen Beitragsrückstand (Beschluss)</option>
          <option value="Expelled">Beendigung durch Ausschluss (Beschluss)</option><option value="Deceased">verstorben</option></select></Field>
        <Field label="Datum"><input type="date" max={reason && reason !== 'Voluntary' ? today() : undefined} value={on} onChange={e => { setOn(e.target.value); setConfirming(false) }} /></Field>
      </div>
      {future && <p className="warning">{reason === 'Deceased' ? 'Das Datum darf nicht in der Zukunft liegen.' : 'Das Datum darf nicht in der Zukunft liegen: Eine Beendigung durch den Verein gilt, sobald sie eingetragen ist. Bitte trag sie an dem Tag ein, an dem sie gelten soll.'}</p>}
      {tooEarly && <p className="warning">{facts.endingFrom
        ? `Laut Statuten ist die Beendigung wegen Beitragsrückstand erst ab ${date(facts.endingFrom)} möglich.`
        : facts.facts ? 'Der Beitragsrückstand zählt noch nicht: Für die Beitragsvorschreibung ist keine Zustellung vermerkt.' : 'Dieses Mitglied hat keinen offenen Beitrag.'}</p>}
      {reason === 'Expelled' && majorities?.unanimousExpulsion && <p className="muted">Ein Ausschluss braucht einen einstimmigen Beschluss: Alle Anwesenden, die abstimmen dürfen, sagen Ja. Eine Enthaltung oder fehlende Stimme gilt nicht als einstimmig. Die betroffene Person stimmt nicht mit.</p>}
      {kind && !tooEarly && <>
        {usable.length > 0 ? <Field label="Beschluss"><select value={resolutionId} onChange={e => setResolutionId(e.target.value)}>
          <option value="">bitte wählen</option>
          {usable.map(r => <option key={r.id} value={r.id}>{r.label} {r.title} (Ja {r.yes}, Nein {r.no}, Enthaltung {r.abstain})</option>)}</select></Field>
          : <p className="muted">Dafür gibt es noch keinen angenommenen Beschluss aus einer Präsidiumssitzung, der dieses Mitglied nennt. Bitte zuerst unter <Link to="/sitzungen">Sitzungen</Link> erfassen. Ein Umlaufbeschluss genügt nicht.</p>}
        {reason === 'Expelled' && majorities?.expulsionGround && <p className="notice-line">{majorities.expulsionGround}</p>}
        <Field label={reason === 'Expelled' ? 'Begründung: Welches Verhalten, und welcher Schaden oder welche Gefahr für den Verein?' : 'Begründung'}>
          <textarea rows={5} maxLength={4000} value={ground} onChange={e => setTexts({ ...texts, [reason]: e.target.value })} /></Field>
        <ReasonHint />
      </>}
      {!confirming && <button className="secondary" disabled={incomplete} onClick={() => setConfirming(true)}>{reason === 'Voluntary' ? 'Austritt erfassen …' : 'Mitgliedschaft beenden …'}</button>}
      {confirming && <>
        {later ? <p className="notice-line">{name} bleibt bis dahin aktives Mitglied mit allen Rechten und Pflichten und ist ab {date(on)} ausgetreten. Bis zum Tag davor lässt sich der Austritt zurückziehen.</p>
          : <p className="warning">{name} ist ab {date(on)} kein aktives Mitglied mehr. Das lässt sich nicht rückgängig machen.</p>}
        <div className="row">
          <button disabled={busy || incomplete} onClick={() => run(() => api.post(`/api/members/${memberId}/exit`, {
            reason, date: on, resolutionId: kind ? resolutionId : null, ground: kind ? ground : null,
          }))}>{later ? 'Austritt eintragen' : 'Endgültig eintragen'}</button>
          <button className="secondary" disabled={busy} onClick={() => setConfirming(false)}>Abbrechen</button>
        </div>
      </>}
      <ErrorBox error={error ?? factsError} />
    </>
  )
}
