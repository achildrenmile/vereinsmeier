import { useState } from 'react'
import { api, today } from '../api'
import type { Majorities } from '../governance/model'
import { ErrorBox, Field, useAction, useLoad } from '../ui'

type Resolution = { id: string; label: string; title: string; outcome: string; body: string; yes: number; no: number; abstain: number }

const needsResolution = (reason: string) => reason === 'Arrears' || reason === 'Expelled'

/** Exit and termination (UC-M-05). A suggestion only fills in the reason; the resolution is always chosen by a person. */
export default function ExitForm({ memberId, resolutions, suggested, onDone }: { memberId: string; resolutions: Resolution[]; suggested: boolean; onDone: () => void }) {
  const [reason, setReason] = useState(suggested ? 'Arrears' : 'Voluntary')
  const [on, setOn] = useState(today())
  const [resolutionId, setResolutionId] = useState('')
  const [run, error, busy] = useAction(onDone)
  const adopted = resolutions.filter(r => r.outcome === 'Adopted' && r.body === 'Praesidium')
  const formal = needsResolution(reason)
  const [majorities] = useLoad(() => api.get<Majorities>('/api/majorities'))

  return (
    <>
      <h3>Austritt / Beendigung</h3>
      {suggested && <p className="warning">Vorschlag wegen Beitragsrückstand. Beendet wird nur mit einem Beschluss des Präsidiums, den du hier auswählst.</p>}
      <div className="grid2">
        <Field label="Grund"><select value={reason} onChange={e => { setReason(e.target.value); setResolutionId('') }}>
          <option value="Voluntary">Austritt</option><option value="Arrears">Beitragsrückstand (Beschluss)</option>
          <option value="Expelled">Ausschluss (Beschluss)</option><option value="Deceased">verstorben</option></select></Field>
        <Field label="Datum"><input type="date" value={on} onChange={e => setOn(e.target.value)} /></Field>
      </div>
      {reason === 'Expelled' && majorities?.unanimousExpulsion && <p className="muted">Ein Ausschluss braucht einen einstimmigen Beschluss des beschlussfähigen Präsidiums: Alle Anwesenden, die abstimmen dürfen, müssen mit Ja erfasst sein. Eine Enthaltung oder fehlende Stimme gilt nicht als einstimmig. Die betroffene Person stimmt nicht mit und zählt nicht.</p>}
      {formal && adopted.length > 0 && <Field label="Beschluss"><select value={resolutionId} onChange={e => setResolutionId(e.target.value)}>
        <option value="">bitte wählen</option>
        {adopted.map(r => <option key={r.id} value={r.id}>{r.label} {r.title}{reason === 'Expelled' && ` (Ja ${r.yes}, Nein ${r.no}, Enthaltung ${r.abstain})`}</option>)}</select></Field>}
      {formal && adopted.length === 0 && <p className="muted">Dafür gibt es noch keinen angenommenen Beschluss. Bitte zuerst unter „Sitzungen“ oder „Beschlüsse“ erfassen.</p>}
      <button className="secondary" disabled={busy || !on || (formal && !resolutionId)} onClick={() => run(() => api.post(`/api/members/${memberId}/exit`, {
        reason, date: on, resolutionId: formal ? resolutionId : null,
      }))}>Beenden</button>
      <ErrorBox error={error} />
    </>
  )
}
