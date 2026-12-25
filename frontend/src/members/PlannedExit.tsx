import { useState } from 'react'
import { api, date } from '../api'
import { ErrorBox, useAction } from '../ui'

/** A voluntary exit with a later date (UC-M-05): until then the member keeps all rights and duties, and the exit can be taken back. */
export default function PlannedExit({ memberId, name, on, active, onDone }: { memberId: string; name: string; on: string; active: boolean; onDone: () => void }) {
  const [confirming, setConfirming] = useState(false)
  const [run, error, busy] = useAction(onDone)
  return (
    <>
      <h3>Geplanter Austritt</h3>
      {active
        ? <p className="notice-line">{name} tritt mit {date(on)} aus und bleibt bis dahin aktives Mitglied mit allen Rechten und Pflichten. Ab diesem Tag setzt die App den Status von selbst auf „ausgetreten“.</p>
        : <p className="warning">Der Austritt gilt erst ab {date(on)}, der Eintrag steht aber schon auf „ausgetreten“. Er stammt aus der Zeit, bevor die App das Datum abgewartet hat. Zieh ihn zurück und trag ihn danach neu ein, dann bleibt {name} bis dahin aktiv.</p>}
      {!confirming && <button className="secondary" onClick={() => setConfirming(true)}>Austritt zurückziehen …</button>}
      {confirming && <>
        <p>Der Austritt wird gelöscht, {name} {active ? 'bleibt' : 'ist wieder'} aktives Mitglied. Das Protokoll hält beides fest.</p>
        <div className="row">
          <button disabled={busy} onClick={() => run(() => api.post(`/api/members/${memberId}/exit/withdraw`))}>Ja, zurückziehen</button>
          <button className="secondary" disabled={busy} onClick={() => setConfirming(false)}>Abbrechen</button>
        </div>
      </>}
      <ErrorBox error={error} />
    </>
  )
}
