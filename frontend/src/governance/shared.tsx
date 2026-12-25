import { useState } from 'react'
import './governance.css'
import { api } from '../api'
import { Field, useLoad } from '../ui'
import type { Member } from '../pages/Members'
import { castingVoteProblem, type CashEntry, type NamedRef, type PraesidiumMember } from './model'

/** Präsidium members with a conflict of interest; they are excluded from the vote. */
export function ConflictPicker({ value, onChange }: { value: string[]; onChange: (ids: string[]) => void }) {
  const [list] = useLoad(() => api.get<PraesidiumMember[]>('/api/praesidium'))
  const toggle = (id: string) => onChange(value.includes(id) ? value.filter(x => x !== id) : [...value, id])
  return (
    <fieldset className="plain">
      <legend className="muted">Befangen (stimmt nicht mit und zählt nicht für die Mehrheit; wer in der Sitzung anwesend ist, zählt für die Beschlussfähigkeit)</legend>
      <div className="checks">{(list ?? []).map(p => (
        <label key={p.id} className="check"><input type="checkbox" checked={value.includes(p.id)} onChange={() => toggle(p.id)} />
          {p.name} <span className="muted">{p.function}</span></label>))}</div>
    </fieldset>
  )
}

/** The vote of the chair on a tie. Without a chair who can decide, it says why; the motion is then rejected. */
export function CastingVote({ chairs, conflicted, present, chairFunction, value, onChange }: {
  chairs: NamedRef[] | null; conflicted: string[]; present: string[] | null; chairFunction?: string; value: string; onChange: (v: string) => void
}) {
  if (!chairs) return null
  const problem = castingVoteProblem(chairs, conflicted, present, chairFunction)
  if (problem) return <p className="notice-line">Gleichstand ohne Dirimierung: {problem} Der Antrag ist damit abgelehnt.</p>
  return (
    <Field label={`Stimme von ${chairs[0].label} bei Gleichstand (Dirimierung: diese Stimme entscheidet)`}>
      <select value={value} onChange={e => onChange(e.target.value)}>
        <option value="">nicht abgestimmt oder enthalten</option><option value="yes">Ja</option><option value="no">Nein</option></select></Field>
  )
}

/** Links to members and cash book entries. Cash entries need read access to the cash book. */
export function LinkPicker({ members, cashEntries, onChange, membersFixed = false }: {
  membersFixed?: boolean; members: string[]; cashEntries: string[]; onChange: (members: string[], cashEntries: string[]) => void
}) {
  const [allMembers] = useLoad(() => api.get<Member[]>('/api/members'))
  const [year, setYear] = useState(() => new Date().getFullYear())
  const [entries] = useLoad(() => api.get<CashEntry[]>(`/api/cash/entries?year=${year}`).catch(() => [] as CashEntry[]), [year])
  const memberName = (id: string) => { const m = allMembers?.find(x => x.id === id); return m ? `${m.firstName} ${m.lastName}` : id }
  const entryName = (id: string) => { const e = entries?.find(x => x.id === id); return e ? `${e.date} ${e.amount} € ${e.text}` : 'Buchung' }

  return (
    <div className="grid2">
      {!membersFixed && <Field label="Betrifft Mitglieder">
        <select value="" onChange={e => e.target.value && onChange([...new Set([...members, e.target.value])], cashEntries)}>
          <option value="">Mitglied hinzufügen …</option>
          {(allMembers ?? []).map(m => <option key={m.id} value={m.id}>{m.number ? `${m.number} ` : ''}{m.firstName} {m.lastName}</option>)}
        </select>
        <Chips ids={members} name={memberName} onRemove={id => onChange(members.filter(x => x !== id), cashEntries)} />
      </Field>}
      <Field label="Betrifft Buchungen">
        <div className="row">
          <input type="number" value={year} onChange={e => setYear(+e.target.value)} style={{ maxWidth: '6rem' }} aria-label="Jahr" />
          <select value="" onChange={e => e.target.value && onChange(members, [...new Set([...cashEntries, e.target.value])])}>
            <option value="">Buchung hinzufügen …</option>
            {(entries ?? []).map(x => <option key={x.id} value={x.id}>{x.date} · {x.amount} € · {x.text}</option>)}
          </select>
        </div>
        <Chips ids={cashEntries} name={entryName} onRemove={id => onChange(members, cashEntries.filter(x => x !== id))} />
      </Field>
    </div>
  )
}

function Chips({ ids, name, onRemove }: { ids: string[]; name: (id: string) => string; onRemove: (id: string) => void }) {
  if (ids.length === 0) return null
  return (
    <div className="chips">{ids.map(id => (
      <span key={id} className="badge">{name(id)} <button type="button" className="link" aria-label="entfernen" onClick={() => onRemove(id)}>×</button></span>
    ))}</div>
  )
}
