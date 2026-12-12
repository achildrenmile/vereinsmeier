import { useState, type ChangeEvent } from 'react'
import { date, eur, today } from '../api'
import { getConfig } from '../config'
import { ErrorBox, Field } from '../ui'
import { ageOf, emptyPerson, FAMILY, isMinor, type ApplicationForm, type Draft, type FormDeclaration, type Person } from './model'

const MAX_PROOF_BYTES = 5 * 1024 * 1024
const PROOF_TYPES = ['application/pdf', 'image/jpeg', 'image/png']

const readBase64 = (file: File) => new Promise<string>((resolve, reject) => {
  const reader = new FileReader()
  reader.onload = () => resolve((reader.result as string).split(',', 2)[1] ?? '')
  reader.onerror = () => reject(reader.error)
  reader.readAsDataURL(file)
})

type Props = {
  form: ApplicationForm
  draft: Draft
  onChange: (patch: Partial<Draft>) => void
  /** Entry from a signed paper form by the Präsidium: no confirmation mails. */
  paper?: boolean
}

/** Fields of the membership application, shared by the public form and the paper entry. */
export default function ApplicationFields({ form, draft: d, onChange, paper = false }: Props) {
  const text = (key: 'firstName' | 'lastName' | 'email' | 'phone' | 'callSign' | 'birthDate' | 'street' | 'postalCode' | 'city' | 'guardianName' | 'guardianEmail') => ({
    value: d[key],
    onChange: (e: ChangeEvent<HTMLInputElement>) => onChange({ [key]: e.target.value }),
  })
  const auto = (value: string) => (paper ? 'off' : value)
  const category = form.feeCategories.find(c => c.key === d.feeCategory)
  const age = ageOf(d.birthDate)

  return (
    <>
      <h2>{paper ? 'Person' : 'Deine Daten'}</h2>
      <div className="grid2">
        <Field label="Vorname *"><input required maxLength={100} autoComplete={auto('given-name')} {...text('firstName')} /></Field>
        <Field label="Nachname *"><input required maxLength={100} autoComplete={auto('family-name')} {...text('lastName')} /></Field>
        <Field label="Geburtsdatum *"><input required type="date" min="1900-01-01" max={today()} autoComplete={auto('bday')} {...text('birthDate')} /></Field>
        <Field label="Rufzeichen (falls vorhanden)"><input maxLength={20} autoCapitalize="characters" autoComplete="off" {...text('callSign')} /></Field>
        <Field label="E-Mail *"><input required type="email" maxLength={254} autoComplete={auto('email')} {...text('email')} /></Field>
        <Field label="Handynummer *"><input required type="tel" maxLength={40} autoComplete={auto('tel')} {...text('phone')} /></Field>
      </div>
      <Field label="Straße und Hausnummer *"><input required maxLength={200} autoComplete={auto('street-address')} {...text('street')} /></Field>
      <div className="grid2">
        <Field label="PLZ *"><input required maxLength={10} autoComplete={auto('postal-code')} {...text('postalCode')} /></Field>
        <Field label="Ort *"><input required maxLength={100} autoComplete={auto('address-level2')} {...text('city')} /></Field>
      </div>

      {isMinor(d.birthDate) && <section aria-label="Erziehungsberechtigte Person">
        <h2>Erziehungsberechtigte Person</h2>
        <p className="muted">{paper
          ? 'Die Person ist unter 18. Trag ein, wer den Antrag als erziehungsberechtigte Person unterschrieben hat.'
          : 'Du bist unter 18. Deshalb muss auch eine erziehungsberechtigte Person deinen Antrag bestätigen. Sie bekommt dafür eine eigene E-Mail, sobald du bestätigt hast.'}</p>
        <div className="grid2">
          <Field label="Name *"><input required maxLength={100} autoComplete="off" {...text('guardianName')} /></Field>
          <Field label="E-Mail *"><input required type="email" maxLength={254} autoComplete="off" {...text('guardianEmail')} /></Field>
        </div>
      </section>}

      <h2>Mitgliedschaft</h2>
      <Field label="Beitragskategorie *">
        <select required value={d.feeCategory} onChange={e => onChange({
          feeCategory: e.target.value, proof: null,
          ...(e.target.value === FAMILY && d.household.length === 0 && { household: [emptyPerson(1)] }),
        })}>
          <option value="">Bitte wählen …</option>
          {form.feeCategories.map(c => (
            <option key={c.key} value={c.key}>{c.label}: {c.amount === 0 ? 'kostenlos' : `${eur(c.amount)} pro Jahr`}{c.requiresProof ? ' (mit Nachweis)' : ''}</option>
          ))}
        </select>
      </Field>
      {category?.maxAge != null && age != null && age > category.maxAge &&
        <p className="error" role="alert">„{category.label}“ gilt nur bis {category.maxAge} Jahre. Bitte wähle eine andere Kategorie.</p>}

      {category?.requiresProof && <ProofUpload key={category.key} draft={d} onChange={onChange} />}
      {d.feeCategory === FAMILY && <Household persons={d.household} paper={paper} onChange={household => onChange({ household })} />}

      {form.course && <>
        <h2>Kurs</h2>
        <label className="check">
          <input type="checkbox" checked={d.course} onChange={e => onChange({ course: e.target.checked })} />
          <span>{paper ? 'Anmeldung zum Kurs' : 'Ich melde mich auch zum Kurs an:'} <strong>{form.course.name}</strong> (freiwillig)
            <br /><span className="muted">Kursgebühr {eur(form.course.fee)}{form.course.startsOn && `, Beginn am ${date(form.course.startsOn)}`}</span></span>
        </label>
      </>}

      <h2>Erklärungen</h2>
      {paper && <p className="muted">Übernimm nur, was auf dem unterschriebenen Antrag angekreuzt ist.</p>}
      {form.declarations.map(x => (
        <Declaration key={x.kind} declaration={x} paper={paper} checked={d.accepted[x.kind]} onChange={v => onChange({ accepted: { ...d.accepted, [x.kind]: v } })} />
      ))}
    </>
  )
}

const linkText = { Statutes: 'Statuten ansehen', Privacy: 'Datenschutzinformation ansehen', Photo: 'Mehr dazu' }

function Declaration({ declaration: x, paper, checked, onChange }: { declaration: FormDeclaration; paper: boolean; checked: boolean; onChange: (v: boolean) => void }) {
  const url = x.url || (x.kind === 'Privacy' ? getConfig().privacyUrl : null)
  return (
    <div className="declaration">
      <label className="check">
        <input type="checkbox" required={x.required} checked={checked} onChange={e => onChange(e.target.checked)} />
        <span>{!x.required && <strong>Freiwillig: </strong>}{x.text}{x.required && ' *'}</span>
      </label>
      {url && /^(https?:\/\/|\/(?!\/))/i.test(url) && <a href={url} target="_blank" rel="noopener">{linkText[x.kind]}</a>}
      {!x.required && !paper && <p className="muted">Deine Aufnahme hängt nicht davon ab.</p>}
    </div>
  )
}

function ProofUpload({ draft, onChange }: { draft: Draft; onChange: (patch: Partial<Draft>) => void }) {
  const [error, setError] = useState<string | null>(null)

  const pick = async (e: ChangeEvent<HTMLInputElement>) => {
    const input = e.target
    const file = input.files?.[0]
    setError(null)
    onChange({ proof: null })
    if (!file) return
    const problem = !PROOF_TYPES.includes(file.type) ? 'Bitte wähle eine PDF-, JPEG- oder PNG-Datei.'
      : file.size > MAX_PROOF_BYTES ? 'Die Datei ist größer als 5 MB. Bitte wähle eine kleinere Datei.'
        : file.size === 0 ? 'Die Datei ist leer.' : null
    if (problem) {
      input.value = ''
      return setError(problem)
    }
    try {
      onChange({ proof: { fileName: file.name, contentBase64: await readBase64(file) } })
    } catch {
      input.value = ''
      setError('Die Datei konnte nicht gelesen werden.')
    }
  }

  return (
    <>
      <Field label="Nachweis, z. B. Schul- oder Studienbestätigung (PDF, JPEG oder PNG, höchstens 5 MB) *">
        <input type="file" accept=".pdf,.jpg,.jpeg,.png,application/pdf,image/jpeg,image/png" required onChange={pick} />
      </Field>
      {draft.proof && <p className="ok" role="status">{draft.proof.fileName} ist ausgewählt.</p>}
      <ErrorBox error={error} />
    </>
  )
}

function Household({ persons, paper, onChange }: { persons: Draft['household']; paper: boolean; onChange: (p: Draft['household']) => void }) {
  const text = (i: number, key: keyof Person) => ({
    value: persons[i][key],
    onChange: (e: ChangeEvent<HTMLInputElement>) => onChange(persons.map((p, j) => (j === i ? { ...p, [key]: e.target.value } : p))),
    autoComplete: 'off',
  })
  const add = () => onChange([...persons, emptyPerson(Math.max(0, ...persons.map(p => p.key)) + 1)])

  return (
    <section aria-label="Weitere Personen im Haushalt">
      <h2>Weitere Personen im Haushalt</h2>
      <p className="muted">{paper ? 'Alle Personen' : 'Trag alle Personen ein'}, die mit {paper ? 'der antragstellenden Person' : 'dir'} Mitglied werden. Der Familienbeitrag gilt für alle gemeinsam.</p>
      {persons.map((p, i) => (
        <fieldset key={p.key} className="card">
          <legend>Person {i + 2}</legend>
          <div className="grid2">
            <Field label="Vorname *"><input required maxLength={100} {...text(i, 'firstName')} /></Field>
            <Field label="Nachname *"><input required maxLength={100} {...text(i, 'lastName')} /></Field>
            <Field label="Geburtsdatum *"><input required type="date" min="1900-01-01" max={today()} {...text(i, 'birthDate')} /></Field>
            <Field label="Rufzeichen (falls vorhanden)"><input maxLength={20} {...text(i, 'callSign')} /></Field>
            <Field label="E-Mail (freiwillig)"><input type="email" maxLength={254} {...text(i, 'email')} /></Field>
            <Field label="Handynummer (freiwillig)"><input type="tel" maxLength={40} {...text(i, 'phone')} /></Field>
          </div>
          {persons.length > 1 && <button type="button" className="link" aria-label={`Person ${i + 2} entfernen`} onClick={() => onChange(persons.filter(x => x.key !== p.key))}>Entfernen</button>}
        </fieldset>
      ))}
      <button type="button" className="secondary" onClick={add}>Person hinzufügen</button>
    </section>
  )
}
