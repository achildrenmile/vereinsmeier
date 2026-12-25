import { useState } from 'react'
import { Link } from 'react-router-dom'
import { api, date, eur } from '../api'
import { decidedByText, typeLabel } from '../memberTypes'
import type { WriteOff } from '../fees/ClaimList'
import Ending from '../members/Ending'
import PlannedExit from '../members/PlannedExit'
import { ErrorBox, Field, useAction, useLoad } from '../ui'

type Resolution = { id: string; label: string; title: string; outcome: string; body: string }
type TypeChange = { id: string; from: string; to: string; date: string; resolutionId: string; resolutionLabel: string | null; resolutionTitle: string | null }
type Lifecycle = {
  memberId: string; type: string; status: string; exitReason: string | null
  terminationLetterAvailable: boolean; typeChanges: TypeChange[]
  targets: { type: string; label: string; decidedBy: string; warnings: string[] }[]
  openClaims: { id: string; year: number; reference: string; outstanding: number; dueDate: string }[]
  household: { id: string; name: string; type: string; payer: boolean; canPay: boolean }[]; householdWarning: string | null; afterExit: string[]
  plannedExit: string | null; canWithdrawExit: boolean
}

/** Member type history and change by resolution (UC-M-04, UC-M-11), payer of the household, termination letter (UC-M-05). */
export default function MemberLifecycle({ memberId, name, exitDate, resolutions, onChanged }: { memberId: string; name: string; exitDate: string | null; resolutions: Resolution[]; onChanged: () => void }) {
  const [data, loadError, reload] = useLoad(() => api.get<Lifecycle>(`/api/members/${memberId}/lifecycle`), [memberId])
  const [writeOffs] = useLoad(() => api.get<WriteOff[]>(`/api/members/${memberId}/write-offs`), [memberId])
  const [targetType, setTarget] = useState('')
  const [resolutionId, setResolutionId] = useState('')
  const [confirmed, setConfirmed] = useState(false)
  const [run, error, busy] = useAction(() => { setTarget(''); setResolutionId(''); setConfirmed(false); reload(); onChanged() })
  if (!data) return <ErrorBox error={loadError} />

  const target = data.targets.find(t => t.type === targetType)
  const usable = resolutions.filter(r => r.outcome === 'Adopted' && r.body === target?.decidedBy)
  const chosen = usable.some(r => r.id === resolutionId) ? resolutionId : ''
  const choose = (t: string) => { setTarget(t); setResolutionId(''); setConfirmed(false) }

  return (
    <>
      {data.canWithdrawExit && exitDate && <PlannedExit memberId={memberId} name={name} on={exitDate} active={data.status === 'Active'} onDone={() => { reload(); onChanged() }} />}

      {data.household.length > 0 && <>
        <h3>Haushalt</h3>
        {data.householdWarning && <p className="warning">{data.householdWarning}</p>}
        <ul className="plain">{data.household.map(p => (
          <li key={p.id} className="choice">
            <div>{p.name} <span className="muted">{typeLabel(p.type)}{p.payer && ', zahlt den Beitrag'}</span></div>
            {p.canPay && <button className="secondary" disabled={busy} onClick={() => run(() => api.post(`/api/members/${p.id}/household-payer`))}>Zahlt ab jetzt</button>}
          </li>))}</ul>
        <p className="muted">Der Beitragslauf verrechnet den Haushalt über die zahlende Person. Bestehende Beiträge bleiben, wo sie sind.</p>
      </>}

      {data.status === 'Active' && <>
        <h3>Mitgliedsart ändern</h3>
        <p className="muted">Derzeit {typeLabel(data.type)}. Ein Wechsel braucht einen angenommenen Beschluss und gilt ab heute.</p>
        <div className="grid2">
          <Field label="Neue Mitgliedsart"><select value={targetType} onChange={e => choose(e.target.value)}>
            <option value="">bitte wählen</option>
            {data.targets.map(t => <option key={t.type} value={t.type}>{typeLabel(t.type)}</option>)}</select></Field>
          {target && usable.length > 0 && <Field label={decidedByText(target.decidedBy)}><select value={chosen} onChange={e => setResolutionId(e.target.value)}>
            <option value="">bitte wählen</option>
            {usable.map(r => <option key={r.id} value={r.id}>{r.label} {r.title}</option>)}</select></Field>}
        </div>
        {target && <>
          {usable.length === 0 && <p className="muted">Nötig ist ein {decidedByText(target.decidedBy)}. Bitte zuerst unter <Link to="/sitzungen">Sitzungen</Link> oder <Link to="/beschluesse">Beschlüsse</Link> erfassen.</p>}
          {target.warnings.map(w => <p key={w} className="warning">{w}</p>)}
          {target.warnings.length > 0 && <label className="check"><input type="checkbox" checked={confirmed} onChange={e => setConfirmed(e.target.checked)} />Ich habe die Hinweise gelesen und möchte die Art trotzdem ändern.</label>}
          <button disabled={busy || !chosen || (target.warnings.length > 0 && !confirmed)}
            onClick={() => run(() => api.post(`/api/members/${memberId}/type`, { type: target.type, resolutionId: chosen, confirmWarnings: confirmed }))}>Mitgliedsart ändern</button>
        </>}
      </>}

      {data.openClaims.length > 0 && <>
        <h3>Offene Beiträge</h3>
        <p className="muted">{data.status === 'Left' ? 'Offene Beiträge bleiben nach dem Austritt bestehen. Es gehen keine Erinnerungen mehr hinaus.' : 'Ein Wechsel der Mitgliedsart löscht keinen bestehenden Beitrag.'}</p>
        <ul>{data.openClaims.map(c => <li key={c.id}>{c.reference}: {eur(c.outstanding)} offen, fällig {date(c.dueDate)}</li>)}</ul>
      </>}

      {data.afterExit.length > 0 && <>
        <h3>{data.plannedExit ? 'Bis zum Austritt zu erledigen' : 'Nach dem Austritt zu erledigen'}</h3>
        <ul>{data.afterExit.map(t => <li key={t}>{t}</li>)}</ul>
      </>}

      {writeOffs != null && writeOffs.length > 0 && <>
        <h3>Abgeschriebene Beiträge</h3>
        <ul>{writeOffs.map(w => <li key={w.claimId}>{w.reference}: {eur(w.amount)} am {date(w.at)} von {w.by}. <span className="muted">{w.reason}{w.resolution && ` (${w.resolution})`}</span></li>)}</ul>
      </>}

      {data.typeChanges.length > 0 && <>
        <h3>Verlauf Mitgliedsart</h3>
        <table>
          <thead><tr><th>Datum</th><th>Wechsel</th><th>Beschluss</th></tr></thead>
          <tbody>
            {data.typeChanges.map(c => (
              <tr key={c.id}>
                <td>{date(c.date)}</td>
                <td className="wrap">{typeLabel(c.from)} → {typeLabel(c.to)}</td>
                <td className="wrap">{c.resolutionLabel ?? '–'}{c.resolutionTitle && <span className="muted hide-sm"> {c.resolutionTitle}</span>}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </>}

      {data.terminationLetterAvailable && <>
        <Ending memberId={memberId} />
      </>}
      <ErrorBox error={error ?? loadError} />
    </>
  )
}
