import { useState } from 'react'
import { api } from '../api'
import { Card, ErrorBox, Field, useAction, useLoad } from '../ui'
import type { PrivacySettings } from './model'
import { Area } from './shared'

/** Contact person, controller details and the retention of answered requests. */
export default function ContactTab() {
  const [s, error] = useLoad(() => api.get<PrivacySettings>('/api/privacy/settings'))
  return s ? <Form initial={s} /> : <ErrorBox error={error} />
}

function Form({ initial }: { initial: PrivacySettings }) {
  const [f, setF] = useState(initial)
  const [saved, setSaved] = useState(false)
  const [run, error, busy] = useAction(() => setSaved(true))
  const set = (patch: Partial<PrivacySettings>) => { setSaved(false); setF({ ...f, ...patch }) }
  return (
    <Card title="Kontakt und Angaben">
      <form onSubmit={e => { e.preventDefault(); run(() => api.put('/api/privacy/settings', f)) }}>
        <p>Die Kontaktperson bekommt Erinnerungen an Fristen und eine Nachricht, wenn jemand eine Einwilligung widerruft. Ist niemand eingetragen, gehen die E-Mails an das Präsidium. Zugriff auf diese Seiten hat nur, wer eine Präsidiumsrolle hat.</p>
        <Field label="Name"><input value={f.contactName ?? ''} onChange={e => set({ contactName: e.target.value || null })} /></Field>
        <div className="grid2">
          <Field label="E-Mail"><input type="email" value={f.contactEmail ?? ''} onChange={e => set({ contactEmail: e.target.value || null })} /></Field>
          <Field label="Telefon (optional)"><input type="tel" value={f.contactPhone ?? ''} onChange={e => set({ contactPhone: e.target.value || null })} /></Field>
        </div>
        <Area label="Angaben zum Verein (Anschrift, ZVR-Zahl, E-Mail, Vertretung)" value={f.controllerDetails} onChange={controllerDetails => set({ controllerDetails })} />
        <Field label="Beantwortete Anfragen löschen nach (Monaten)">
          <input className="short" type="number" min={1} max={120} required value={f.requestRetentionMonths} onChange={e => set({ requestRetentionMonths: +e.target.value })} /></Field>
        <Field label="Erinnerung an die überfällige Jahresprüfung höchstens alle (Monate)">
          <input className="short" type="number" min={1} max={12} required value={f.reviewReminderMonths} onChange={e => set({ reviewReminderMonths: +e.target.value })} /></Field>
        <ErrorBox error={error} />
        <button disabled={busy}>Speichern</button> {saved && <span className="ok" role="status">Gespeichert.</span>}
      </form>
    </Card>
  )
}
