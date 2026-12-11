import { useState } from 'react'
import { getConfig } from '../config'
import { ErrorBox, Field, LegalLinks, Logo } from '../ui'

/** Public membership application (no login). */
export default function Application({ club }: { club: string }) {
  const [f, setF] = useState({ firstName: '', lastName: '', email: '', phone: '', callSign: '', birthDate: '', street: '', postalCode: '', city: '', feeCategory: 'single', privacyConsent: false, website: '' })
  const [error, setError] = useState<string | null>(null)
  const [done, setDone] = useState(false)
  const set = (k: string) => (e: React.ChangeEvent<HTMLInputElement | HTMLSelectElement>) =>
    setF({ ...f, [k]: e.target.type === 'checkbox' ? (e.target as HTMLInputElement).checked : e.target.value })

  const submit = async (e: React.FormEvent) => {
    e.preventDefault()
    setError(null)
    const res = await fetch('/api/applications', {
      method: 'POST', headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ ...f, birthDate: f.birthDate || null, householdHeadId: null }),
    })
    if (res.ok) setDone(true)
    else setError((await res.json().catch(() => null))?.error ?? 'Antrag konnte nicht gesendet werden.')
  }

  const privacyUrl = getConfig().privacyUrl
  if (done) return <div className="login"><Logo className="logo-big" /><h1>Danke!</h1><p>Dein Antrag ist eingegangen. Über die Aufnahme entscheidet das Präsidium, du bekommst dann eine E-Mail.</p><LegalLinks /></div>
  return (
    <>
    <form className="narrow card" onSubmit={submit}>
      {/* Honeypot for bots: hidden from people and screen readers. */}
      <input type="text" name="website" value={f.website} onChange={set('website')} tabIndex={-1} autoComplete="off" aria-hidden="true"
        style={{ position: 'absolute', left: '-10000px', width: 1, height: 1, overflow: 'hidden' }} />
      <div className="form-head"><Logo /><h1>Mitgliedsantrag {club}</h1></div>
      <div className="grid2">
        <Field label="Vorname *"><input required value={f.firstName} onChange={set('firstName')} /></Field>
        <Field label="Nachname *"><input required value={f.lastName} onChange={set('lastName')} /></Field>
      </div>
      <Field label="E-Mail *"><input required type="email" value={f.email} onChange={set('email')} /></Field>
      <div className="grid2">
        <Field label="Telefon"><input value={f.phone} onChange={set('phone')} /></Field>
        <Field label="Rufzeichen"><input value={f.callSign} onChange={set('callSign')} /></Field>
      </div>
      <Field label="Geburtsdatum"><input type="date" value={f.birthDate} onChange={set('birthDate')} /></Field>
      <Field label="Straße"><input value={f.street} onChange={set('street')} /></Field>
      <div className="grid2">
        <Field label="PLZ"><input value={f.postalCode} onChange={set('postalCode')} /></Field>
        <Field label="Ort"><input value={f.city} onChange={set('city')} /></Field>
      </div>
      <Field label="Beitragskategorie">
        <select value={f.feeCategory} onChange={set('feeCategory')}>
          <option value="single">Einzelmitglied</option>
          <option value="family">Familie</option>
          <option value="youth">Unter 18</option>
          <option value="student">Schüler/in oder Student/in (Nachweis nötig)</option>
        </select>
      </Field>
      <label className="check"><input type="checkbox" checked={f.privacyConsent} onChange={set('privacyConsent')} />
        <span>Ich habe die {privacyUrl ? <a href={privacyUrl} target="_blank" rel="noopener">Datenschutzerklärung</a> : 'Datenschutzerklärung'} gelesen und stimme der Verarbeitung meiner Daten für die Mitgliederverwaltung zu. *</span></label>
      <ErrorBox error={error} />
      <button type="submit">Antrag senden</button>
    </form>
    <LegalLinks />
    </>
  )
}
