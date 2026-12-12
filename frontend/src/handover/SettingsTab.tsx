import { useEffect, useState } from 'react'
import { api } from '../api'
import { Card, ErrorBox, Field, useAction, useLoad } from '../ui'
import type { HandoverSettings } from './model'

/** Standard list and periods of the handover. */
export default function SettingsTab() {
  const [saved, error, reload] = useLoad(() => api.get<HandoverSettings>('/api/handover/settings'))
  const [f, setF] = useState<HandoverSettings | null>(null)
  const [run, actionError, busy] = useAction(reload)
  useEffect(() => { if (saved) setF(saved) }, [saved])
  if (!f) return <ErrorBox error={error} />
  const num = (k: 'retentionMonths' | 'reminderDays' | 'suggestMonths') => (e: React.ChangeEvent<HTMLInputElement>) => setF({ ...f, [k]: Number(e.target.value) })
  const item = (i: number, patch: Partial<HandoverSettings['standardItems'][number]>) => setF({ ...f, standardItems: f.standardItems.map((x, j) => (j === i ? { ...x, ...patch } : x)) })
  return (
    <Card title="Einstellungen der Übergabe">
      <Field label="Abgeschlossene Übergaben löschen nach (Monate)"><input type="number" min={1} max={120} value={f.retentionMonths} onChange={num('retentionMonths')} /></Field>
      <Field label="Erinnerung an offene Punkte nach dem Ende alle (Tage)"><input type="number" min={1} max={60} value={f.reminderDays} onChange={num('reminderDays')} /></Field>
      <Field label="Übergabe vorschlagen für (Monate nach dem Ende)"><input type="number" min={1} max={36} value={f.suggestMonths} onChange={num('suggestMonths')} /></Field>
      <h3>Standardliste</h3>
      <p className="muted">Diese Punkte kommen in jede neue Übergabe, bei Angabe einer Funktion nur für Personen mit dieser Funktion. Keine Passwörter oder PINs.</p>
      {f.standardItems.map((s, i) => <div key={i} className="entry">
        <Field label="Text"><input value={s.text} maxLength={200} onChange={e => item(i, { text: e.target.value })} /></Field>
        <Field label="Nur für die Funktion (leer: für alle)"><input value={s.function ?? ''} maxLength={100} onChange={e => item(i, { function: e.target.value })} /></Field>
        <button className="link" onClick={() => setF({ ...f, standardItems: f.standardItems.filter((_, j) => j !== i) })}>Entfernen</button>
      </div>)}
      <button className="secondary" onClick={() => setF({ ...f, standardItems: [...f.standardItems, { text: '', function: null }] })}>Punkt hinzufügen</button>
      <ErrorBox error={actionError} />
      <div className="row"><button disabled={busy} onClick={() => run(() => api.put('/api/handover/settings', f))}>Speichern</button></div>
    </Card>
  )
}
