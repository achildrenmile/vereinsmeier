import { Fragment, useState } from 'react'
import { api, date, eur, openFile, today } from '../api'
import PaymentForm from '../components/PaymentForm'
import ClaimPayments from './ClaimPayments'
import { ResolutionSelect } from '../privacy/shared'
import { Badge, Card, ErrorBox, Field, useAction, useLoad } from '../ui'

export type Claim = { id: string; memberId: string; year: number; category: string; amount: number; paidAmount: number; dueDate: string; reference: string; status: string; dunningLevel: number; notifiedOn: string | null; notifiedByLetter: boolean }
type Form = 'pay' | 'payments' | 'pause' | 'writeOff'
type Pause = { id: string; startsOn: string; until: string | null; reason: string; startedBy: string }
export type FeePerson = { memberId: string; number: number | null; name: string; withoutEmail: boolean; pause: Pause | null; left: boolean; leftOn: string | null }

export type WriteOff = { claimId: string; memberId: string; name: string; year: number; reference: string; claimAmount: number; paidAmount: number; amount: number; reason: string; resolution: string | null; at: string; by: string }

/** Claims of the year with the person behind them, payments, dunning pause and write-off (UC-F-03, UC-F-04). */
export default function ClaimList({ year, claims, people, writeOffs, praesidium, onChanged }: {
  year: number; claims: Claim[]; people: FeePerson[]; writeOffs: WriteOff[]; praesidium: boolean; onChanged: () => void
}) {
  const [open, setOpen] = useState<{ id: string; form: Form } | null>(null)
  const toggle = (id: string, form: Form) => setOpen(open?.id === id && open.form === form ? null : { id, form })
  const done = () => { setOpen(null); onChanged() }

  return (
    <Card title={`Beiträge ${year}`}>
      <table>
        <thead><tr><th>Mitglied</th><th>Betrag</th><th>Status</th><th className="hide-sm"></th></tr></thead>
        <tbody>{claims.map(c => {
          const person = people.find(p => p.memberId === c.memberId)
          const pause = person?.pause
          const off = writeOffs.find(w => w.claimId === c.id)
          // On a phone the actions get a line of their own below the claim.
          const actions = <>
            <button className="link" onClick={() => openFile(`/api/fees/claims/${c.id}/notice.pdf`)}>PDF</button>
            <button className="link" onClick={() => toggle(c.id, 'payments')}>Zahlungen</button>
            {c.status === 'Open' && <>
              <button className="link" onClick={() => toggle(c.id, 'pay')}>Zahlung erfassen</button>
              {!person?.left && <button className="link" onClick={() => toggle(c.id, 'pause')}>{pause ? 'Mahnpause beenden' : 'Mahnpause'}</button>}
              {praesidium && <button className="link" onClick={() => toggle(c.id, 'writeOff')}>Abschreiben</button>}
            </>}
            {c.status === 'Cancelled' && c.paidAmount < c.amount && <button className="link" onClick={() => toggle(c.id, 'pay')}>Späte Zahlung erfassen</button>}
          </>
          return (
            <Fragment key={c.id}>
              <tr>
                <td className="wrap">{person?.name}<br /><span className="muted">{c.reference}</span>
                  {person?.left && <><br /><Badge>ausgetreten{person.leftOn && ` am ${date(person.leftOn)}`}</Badge></>}</td>
                <td>{eur(c.amount)}{c.status === 'Open' && c.paidAmount > 0 && <><br /><span className="muted">offen {eur(c.amount - c.paidAmount)}</span></>}
                  {c.status === 'Cancelled' && <><br /><span className="muted">bezahlt {eur(c.paidAmount)}</span></>}</td>
                <td className="wrap"><ClaimStatus c={c} />{c.status === 'Open' && pause && <> <Badge>Mahnpause{pause.until && ` bis ${date(pause.until)}`}</Badge></>}
                  {c.notifiedOn && <div className="muted">{c.notifiedByLetter ? 'Brief' : 'E-Mail'} am {date(c.notifiedOn)}</div>}
                  {off && <div className="muted">{eur(off.amount)} am {date(off.at)} von {off.by}: {off.reason}{off.resolution && ` (${off.resolution})`}</div>}</td>
                <td className="wrap hide-sm">{actions}</td>
              </tr>
              <tr className="only-sm"><td colSpan={3} className="wrap">{actions}</td></tr>
              {open?.id === c.id && <tr><td colSpan={4} className="wrap">
                {open.form === 'pay' && <PaymentForm claim={c} writtenOff={c.status === 'Cancelled'} onCancel={() => setOpen(null)} onDone={done} />}
                {open.form === 'payments' && <ClaimPayments claimId={c.id} onChanged={onChanged} onClose={() => setOpen(null)} />}
                {open.form === 'pause' && <PauseForm memberId={c.memberId} name={person?.name ?? ''} pause={pause ?? null} onCancel={() => setOpen(null)} onDone={done} />}
                {open.form === 'writeOff' && <WriteOffForm claim={c} name={person?.name ?? ''} onCancel={() => setOpen(null)} onDone={done} />}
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
  if (c.status === 'Cancelled') return <Badge>abgeschrieben</Badge>
  if (!c.notifiedOn) return <Badge tone="bad">Vorschreibung nicht versendet</Badge>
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
        : <p className="muted">{name} bekommt ab heute keine Erinnerungen und wird nicht zur Beendigung vorgeschlagen. Die Beiträge bleiben offen.</p>}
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

/** Gives up the open rest; payments stay and nothing is deleted. */
function WriteOffForm({ claim, name, onCancel, onDone }: { claim: Claim; name: string; onCancel: () => void; onDone: () => void }) {
  const [reason, setReason] = useState('')
  const [resolutionId, setResolutionId] = useState('')
  const [run, error, busy] = useAction(onDone)
  return (
    <form onSubmit={e => { e.preventDefault(); void run(() => api.post(`/api/fees/claims/${claim.id}/write-off`, { reason, resolutionId: resolutionId || null })) }}>
      <p className="warning">{name} muss {eur(claim.amount - claim.paidAmount)} aus {claim.reference} nicht mehr bezahlen.{claim.paidAmount > 0 && ` Die bereits bezahlten ${eur(claim.paidAmount)} bleiben verbucht.`} Das lässt sich nicht rückgängig machen.</p>
      <div className="grid2">
        <Field label="Begründung"><input required maxLength={500} value={reason} onChange={e => setReason(e.target.value)} /></Field>
        <ResolutionSelect value={resolutionId} onChange={setResolutionId} />
      </div>
      <div className="row">
        <button disabled={busy || !reason.trim()}>Offenen Betrag abschreiben</button>
        <button type="button" className="link" onClick={onCancel}>Abbrechen</button>
      </div>
      <ErrorBox error={error} />
    </form>
  )
}

export const useFeePeople = (year: number) => useLoad(() => api.get<FeePerson[]>(`/api/fees/people?year=${year}`), [year])
