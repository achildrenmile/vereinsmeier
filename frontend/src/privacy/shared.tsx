import { useState } from 'react'
import { api } from '../api'
import { Field, useLoad } from '../ui'

export const Area = ({ label, value, onChange, rows = 3, hint }: { label: string; value: string; onChange: (v: string) => void; rows?: number; hint?: string }) => (
  <Field label={label}>
    <textarea rows={rows} value={value} onChange={e => onChange(e.target.value)} />
    {hint && <span className="muted">{hint}</span>}
  </Field>
)

/** Optional link to an adopted resolution. */
export function ResolutionSelect({ value, onChange }: { value: string; onChange: (id: string) => void }) {
  const [list] = useLoad(() => api.get<{ id: string; label: string; title: string; outcome: string }[]>('/api/resolutions?historic=true'))
  return (
    <Field label="Beschluss (optional)">
      <select value={value} onChange={e => onChange(e.target.value)}>
        <option value="">ohne Beschluss</option>
        {(list ?? []).filter(r => r.outcome === 'Adopted').map(r => <option key={r.id} value={r.id}>{r.label} {r.title}</option>)}
      </select>
    </Field>
  )
}

/** A text to copy by hand; the app never sends it. */
export function CopyText({ label, text, rows = 12 }: { label: string; text: string; rows?: number }) {
  const [state, setState] = useState('')
  return (
    <>
      <Field label={label}><textarea readOnly rows={rows} value={text} onFocus={e => e.target.select()} /></Field>
      <button type="button" className="secondary" onClick={() => navigator.clipboard.writeText(text)
        .then(() => setState('Kopiert.'), () => setState('Kopieren ist nicht möglich. Bitte markiere den Text und kopiere ihn von Hand.'))}>Text kopieren</button>
      <span role="status" className="muted">{state}</span>
    </>
  )
}

/** A button that asks once more before it acts. */
export function Confirm({ label, question, yes, disabled, onYes }: { label: string; question: string; yes: string; disabled?: boolean; onYes: () => void }) {
  const [asking, setAsking] = useState(false)
  if (!asking) return <button type="button" className="secondary" disabled={disabled} onClick={() => setAsking(true)}>{label}</button>
  return (
    <div role="group" aria-label={label}>
      <p>{question}</p>
      <button type="button" autoFocus disabled={disabled} onClick={() => { setAsking(false); onYes() }}>{yes}</button>
      <button type="button" className="secondary" onClick={() => setAsking(false)}>Abbrechen</button>
    </div>
  )
}
