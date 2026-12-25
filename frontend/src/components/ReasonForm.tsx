import { useState, type ReactNode } from 'react'
import { ErrorBox, Field, useAction } from '../ui'

/** A button that first asks for the mandatory reason of a correction. */
export default function ReasonForm({ label, confirm, children, onSubmit, onDone }: {
  label: string; confirm: string; children?: ReactNode; onSubmit: (reason: string) => Promise<unknown>; onDone: () => void
}) {
  const [open, setOpen] = useState(false)
  const [reason, setReason] = useState('')
  const [run, error, busy] = useAction(() => { setOpen(false); setReason(''); onDone() })
  if (!open) return <button className="link" onClick={() => setOpen(true)}>{label}</button>
  return (
    <form onSubmit={e => { e.preventDefault(); void run(() => onSubmit(reason)) }}>
      {children && <p className="muted">{children}</p>}
      <Field label="Begründung"><input required autoFocus maxLength={500} value={reason} onChange={e => setReason(e.target.value)} /></Field>
      <div className="row">
        <button disabled={busy || !reason.trim()}>{confirm}</button>
        <button type="button" className="link" onClick={() => setOpen(false)}>Abbrechen</button>
      </div>
      <ErrorBox error={error} />
    </form>
  )
}
