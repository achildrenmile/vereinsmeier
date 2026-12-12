import { Fragment, useState } from 'react'
import { api, date, eur, openFile, today } from '../api'
import PaymentForm from '../components/PaymentForm'
import { Badge, Card, ErrorBox, Field, useAction, useLoad } from '../ui'

export type Claim = { id: string; memberId: string; year: number; category: string; amount: number; paidAmount: number; dueDate: string; reference: string; status: string; dunningLevel: number; notifiedOn: string | null }
type Pause = { id: string; startsOn: string; until: string | null; reason: string; startedBy: string }
export type FeePerson = { memberId: string; number: number | null; name: string; withoutEmail: boolean; pause: Pause | null; left: boolean; leftOn: string | null }

/** Claims of the year with the person behind them, payments and the dunning pause (UC-F-03, UC-F-04). */
export default function ClaimList({ year, claims, people, onChanged }: { year: number; claims: Claim[]; people: FeePerson[]; onChanged: () => void }) {
  const [open, setOpen] = useState<{ id: string; form: 'pay' | 'pause' } | null>(null)
  const toggle = (id: string, form: 'pay' | 'pause') => setOpen(open?.id === id && open.form === form ? null : { id, form })
  const done = () => { setOpen(null); onChanged() }

  return (
    <Card title={`Forderungen ${year}`}>
      <table>
        <thead><tr><th>Mitglied</th><th>Betrag</th><th>Status</th><th></th></tr></thead>
        <tbody>{claims.map(c => {
          const person = people.find(p => p.memberId === c.memberId)
          const pause = person?.pause
          return (
            <Fragment key={c.id}>
              <tr>
                <td className="wrap">{person?.name}<br /><span className="muted">{c.reference}</span>
                  {person?.left && <><br /><Badge>ausgetreten{person.leftOn && ` am ${date(person.leftOn)}`}</Badge></>}</td>
                <td>{eur(c.amount)}{c.status === 'Open' && c.paidAmount > 0 && <><br /><span className="muted">offen {eur(c.amount - c.paidAmount)}</span></>}</td>
                <td><ClaimStatus c={c} />{c.status === 'Open' && pause && <> <Badge>Mahnpause{pause.until && ` bis ${date(pause.until)}`}</Badge></>}</td>
                <td className="wrap"><button className="link" onClick={() => openFile(`/api/fees/claims/${c.id}/notice.pdf`)}>PDF</button>
                  {c.status === 'Open' && <>
                    <button className="link" onClick={() => toggle(c.id, 'pay')}>Zahlung erfassen</button>
                    {!person?.left && <button className="link" onClick={() => toggle(c.id, 'pause')}>{pause ? 'Mahnpause beenden' : 'Mahnpause'}</button>}
                  </>}</td>
              </tr>
              {open?.id === c.id && <tr><td colSpan={4} className="wrap">
                {open.form === 'pay' && <PaymentForm claim={c} onCancel={() => setOpen(null)} onDone={done} />}
                {open.form === 'pause' && <PauseForm memberId={c.memberId} name={person?.name ?? ''} pause={pause ?? null} onCancel={() => setOpen(null)} onDone={done} />}
              </td></tr>}
            </Fragment>
          )
        })}</tbody>
      </table>
    </Card>
  )
}

function ClaimStatus({ c }: { c: Claim }) {
  if (c.status === 'Paid') return <Badge tone="ok">bezahlt</Badge>
  if (c.dunningLevel > 0) return <Badge tone="bad">Mahnstufe {c.dunningLevel}</Badge>
  return <Badge tone="warn">{c.paidAmount > 0 ? 'teilweise bezahlt' : 'offen'}</Badge>
}

/** Sets or ends the pause of the member; it covers all claims of that person. */
function PauseForm({ memberId, name, pause, onCancel, onDone }: { memberId: string; name: string; pause: Pause | null; onCancel: () => void; onDone: () => void }) {
  const [reason, setReason] = useState('')
  const [until, setUntil] = useState('')
  const [run, error, busy] = useAction(onDone)
  return (
    <form onSubmit={e => {
      e.preventDefault()
      void run(() => pause ? api.post(`/api/fees/members/${memberId}/pause/end`, { reason }) : api.post(`/api/fees/members/${memberId}/pause`, { reason, until: until || null }))
    }}>
      {pause
        ? <p>Mahnpause für {name} seit {date(pause.startsOn)}{pause.until && `, bis ${date(pause.until)}`}: {pause.reason} <span className="muted">({pause.startedBy})</span></p>
        : <p className="muted">{name} bekommt ab heute keine Erinnerungen und wird nicht zur Beendigung vorgeschlagen. Die Forderungen bleiben offen.</p>}
      <div className="grid2">
        <Field label={pause ? 'Warum endet die Pause?' : 'Begründung'}><input required maxLength={500} value={reason} onChange={e => setReason(e.target.value)} /></Field>
        {!pause && <Field label="Letzter Tag (leer: bis jemand sie beendet)"><input type="date" min={today()} value={until} onChange={e => setUntil(e.target.value)} /></Field>}
      </div>
      <div className="row">
        <button disabled={busy || !reason.trim()}>{pause ? 'Mahnpause beenden' : 'Mahnpause setzen'}</button>
        <button type="button" className="link" onClick={onCancel}>Abbrechen</button>
      </div>
      <ErrorBox error={error} />
    </form>
  )
}

export const useFeePeople = (year: number) => useLoad(() => api.get<FeePerson[]>(`/api/fees/people?year=${year}`), [year])
