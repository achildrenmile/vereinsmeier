import { useState } from 'react'
import { api, date, eur, openFile, today } from '../api'
import { Card, ErrorBox, Field, useAction, useLoad } from '../ui'

type Letter = { claimId: string; memberId: string; number: number | null; name: string; reference: string; outstanding: number; level: number; label: string; dueSince: string }

/** Reminders for members without an e-mail address: print, deliver, record the real day (UC-F-03). */
export default function ReminderLetters({ onChanged }: { onChanged: () => void }) {
  const [list, loadError, reload] = useLoad(() => api.get<Letter[]>('/api/fees/reminder-letters'))
  const [skipped, setSkipped] = useState<string[]>([])
  const [on, setOn] = useState(today())
  const [run, error, busy] = useAction()
  if (!list || list.length === 0) return <ErrorBox error={loadError} />
  const chosen = list.filter(l => !skipped.includes(l.claimId))
  return (
    <Card title="Erinnerungen als Brief">
      <p>Diese Mitglieder haben keine E-Mail-Adresse. Bitte die Briefe ausdrucken, zustellen und danach den Tag der Zustellung vermerken. Die nächste Frist zählt ab diesem Tag.</p>
      <button className="secondary" disabled={busy} onClick={() => run(() => openFile('/api/fees/reminder-letters.pdf'))}>Erinnerungsbriefe als PDF ({list.length})</button>
      <div className="checks">{list.map(l => (
        <label key={l.claimId} className="check"><input type="checkbox" checked={!skipped.includes(l.claimId)} onChange={e => setSkipped(e.target.checked ? skipped.filter(x => x !== l.claimId) : [...skipped, l.claimId])} />
          <span>{l.name}{l.number != null && ` (Nr. ${l.number})`}: {l.label}, {eur(l.outstanding)} <span className="muted">{l.reference}, fällig seit {date(l.dueSince)}</span></span></label>))}</div>
      <Field label="Tag der Zustellung"><input type="date" max={today()} value={on} onChange={e => setOn(e.target.value)} /></Field>
      <button disabled={busy || !on || chosen.length === 0} onClick={() => run(async () => {
        await api.post('/api/fees/reminder-letters/delivered', { date: on, letters: chosen.map(l => ({ claimId: l.claimId, level: l.level })) })
        reload(); onChanged()
      })}>Als zugestellt vermerken ({chosen.length})</button>
      <ErrorBox error={error ?? loadError} />
    </Card>
  )
}
