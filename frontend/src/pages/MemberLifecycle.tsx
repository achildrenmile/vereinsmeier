import { useState } from 'react'
import { api, date, openFile } from '../api'
import { ErrorBox, Field, useAction, useLoad } from '../ui'

type Resolution = { id: string; label: string; title: string; outcome: string; body: string }
type TypeChange = { id: string; from: string; to: string; date: string; resolutionId: string; resolutionLabel: string | null; resolutionTitle: string | null }
type Lifecycle = {
  memberId: string; type: string; status: string; exitReason: string | null; exemptionProofUntil: string | null
  terminationLetterAvailable: boolean; typeChanges: TypeChange[]
}

const typeText = (t: string) => (t === 'Ordinary' ? 'ordentlich' : 'Förder')

/** Member type history and change by resolution (UC-M-04), termination letter (UC-M-05). */
export default function MemberLifecycle({ memberId, resolutions }: { memberId: string; resolutions: Resolution[] }) {
  const [data, loadError, reload] = useLoad(() => api.get<Lifecycle>(`/api/members/${memberId}/lifecycle`), [memberId])
  const adopted = resolutions.filter(r => r.outcome === 'Adopted' && r.body === 'Praesidium')
  const [resolutionId, setResolutionId] = useState('')
  const [run, error, busy] = useAction(reload)
  if (!data) return <ErrorBox error={loadError} />

  const target = data.type === 'Ordinary' ? 'Supporting' : 'Ordinary'
  const chosen = resolutionId || adopted[0]?.id || ''

  return (
    <>
      {data.exemptionProofUntil && <dl className="facts"><dt>Nachweis gültig bis</dt><dd>{date(data.exemptionProofUntil)}</dd></dl>}

      {data.status === 'Active' && <>
        <h3>Mitgliedsart ändern</h3>
        <p className="muted">Derzeit {typeText(data.type)}mitglied. Der Wechsel geht nur mit einem angenommenen Präsidiumsbeschluss.</p>
        {adopted.length === 0 ? <p className="muted">Zuerst den Beschluss unter „Beschlüsse“ erfassen.</p> : <div className="row">
          <Field label="Beschluss"><select value={chosen} onChange={e => setResolutionId(e.target.value)}>
            {adopted.map(r => <option key={r.id} value={r.id}>{r.label} {r.title}</option>)}</select></Field>
          <button className="secondary" disabled={busy || !chosen}
            onClick={() => run(() => api.post(`/api/members/${memberId}/type`, { type: target, resolutionId: chosen }))}>
            {target === 'Ordinary' ? 'Zu ordentlichem Mitglied' : 'Zu Fördermitglied'}
          </button>
        </div>}
      </>}

      {data.typeChanges.length > 0 && <>
        <h3>Verlauf Mitgliedsart</h3>
        <table>
          <thead><tr><th>Datum</th><th>Wechsel</th><th>Beschluss</th></tr></thead>
          <tbody>
            {data.typeChanges.map(c => (
              <tr key={c.id}>
                <td>{date(c.date)}</td>
                <td>{typeText(c.from)} → {typeText(c.to)}</td>
                <td>{c.resolutionLabel ?? '–'}{c.resolutionTitle && <span className="muted hide-sm"> {c.resolutionTitle}</span>}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </>}

      {data.terminationLetterAvailable && <>
        <h3>Beendigung</h3>
        <p className="muted">Die Mitgliedschaft wurde per Beschluss beendet. Das Schreiben an das Mitglied:</p>
        <button className="secondary" onClick={() => run(() => openFile(`/api/members/${memberId}/termination-letter.pdf`))}>Kündigungsschreiben (PDF)</button>
      </>}
      <ErrorBox error={error ?? loadError} />
    </>
  )
}
