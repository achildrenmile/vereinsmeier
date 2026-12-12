import { useEffect, useRef, useState, type FormEvent } from 'react'
import { publicRequest } from '../api'
import ApplicationFields from '../applications/Fields'
import { emptyDraft, isMinor, toRequest, type ApplicationForm, type Draft } from '../applications/model'
import { submitApplication } from '../applications/submit'
import { getConfig } from '../config'
import { ErrorBox, LegalLinks, BrandGroup, useLoad } from '../ui'

/** Public membership application (no login, UC-M-01). */
export default function Application({ club }: { club: string }) {
  const [form, loadError, reload] = useLoad(() => publicRequest<ApplicationForm>('GET', '/api/applications/form'))
  const [draft, setDraft] = useState<Draft>(emptyDraft)
  const [website, setWebsite] = useState('')
  const [error, setError] = useState<string | null>(null)
  /** Number of tried values while the proof of work runs; null: not sending. */
  const [tried, setTried] = useState<number | null>(null)
  const [done, setDone] = useState(false)
  const running = useRef<AbortController | null>(null)
  useEffect(() => () => running.current?.abort(), [])

  if (form && !form.open) return <Closed club={club} />
  if (done) return <Sent draft={draft} days={form?.confirmationDays ?? 7} />

  const submit = async (e: FormEvent) => {
    e.preventDefault()
    if (!form || tried != null) return
    setError(null)
    setTried(0)
    const abort = running.current = new AbortController()
    try {
      await submitApplication({ ...toRequest(draft, form), website }, setTried, abort.signal)
      setDone(true)
    } catch (err) {
      if (!abort.signal.aborted) setError((err as Error).message)
    } finally {
      setTried(null)
    }
  }

  return (
    <>
      <form className="narrow card application" onSubmit={submit}>
        {/* Honeypot for bots: hidden from people and screen readers. */}
        <input type="text" name="website" value={website} onChange={e => setWebsite(e.target.value)} tabIndex={-1} autoComplete="off" aria-hidden="true"
          style={{ position: 'absolute', left: '-10000px', width: 1, height: 1, overflow: 'hidden' }} />
        <BrandGroup big />
        <h1>Mitgliedsantrag {club}</h1>
        <div className="notice">
          <p><strong>Vor der Aufnahme zahlst du nichts.</strong> Den ersten Beitrag überweist du erst, wenn dein Antrag angenommen ist.</p>
          <p>Nach dem Absenden bekommst du eine E-Mail mit einem Link. Erst wenn du ihn bestätigst, wird dein Antrag bearbeitet.</p>
        </div>
        {loadError && <>
          <ErrorBox error={loadError} />
          <button type="button" className="secondary" onClick={reload}>Noch einmal versuchen</button>
        </>}
        {!form && !loadError && <p className="muted" role="status">Formular wird geladen …</p>}
        {form && <>
          <p className="muted">Felder mit * sind Pflichtfelder.</p>
          <fieldset className="plain" disabled={tried != null}>
            <ApplicationFields form={form} draft={draft} onChange={patch => setDraft(d => ({ ...d, ...patch }))} />
          </fieldset>
          <ErrorBox error={error} />
          <button type="submit" disabled={tried != null}>{tried != null ? 'Wird gesendet …' : 'Antrag senden'}</button>
          <div role="status">
            {tried != null && <p className="muted">Sicherheitsprüfung gegen automatische Anträge läuft. Das dauert meist nur ein paar Sekunden, bitte lass die Seite offen.
              {tried > 0 && <span aria-hidden="true"> ({tried.toLocaleString('de-AT')} Versuche)</span>}</p>}
          </div>
        </>}
      </form>
      <LegalLinks />
    </>
  )
}

/** The club has not opened the form: no form, only a hint and the way to the club. */
function Closed({ club }: { club: string }) {
  const imprintUrl = getConfig().imprintUrl
  return (
    <>
      <section className="narrow card application">
        <BrandGroup big />
        <h1>Mitgliedsantrag {club}</h1>
        <p role="status">Der Online-Antrag ist derzeit nicht geöffnet.</p>
        <p>Wenn du Mitglied werden möchtest, melde dich bitte direkt beim Verein{imprintUrl ? <>: Die Kontaktdaten stehen im <a className="tap" href={imprintUrl} target="_blank" rel="noopener">Impressum</a>.</> : '.'}</p>
      </section>
      <LegalLinks />
    </>
  )
}

const dayText = (n: number) => (n === 1 ? 'einen Tag' : `${n} Tage`)

function Sent({ draft, days }: { draft: Draft; days: number }) {
  const heading = useRef<HTMLHeadingElement>(null)
  useEffect(() => { window.scrollTo(0, 0); heading.current?.focus() }, [])
  return (
    <>
      <section className="narrow card application">
        <BrandGroup big />
        <h1 ref={heading} tabIndex={-1}>Fast fertig: Bitte bestätige deinen Antrag</h1>
        <p>Danke, {draft.firstName}! Wir haben dir eine E-Mail an <strong>{draft.email}</strong> geschickt.</p>
        <ol>
          <li>Öffne die E-Mail und klick auf den Link. Er gilt <strong>{dayText(days)}</strong>.</li>
          <li>Bestätige auf der Seite, die sich öffnet, deinen Antrag.</li>
          {isMinor(draft.birthDate) && <li>Danach bekommt {draft.guardianName} eine eigene E-Mail und muss ebenfalls bestätigen.</li>}
          <li>Danach entscheidet das Präsidium, und du bekommst Bescheid per E-Mail.</li>
        </ol>
        <p>Keine E-Mail da? Schau bitte auch im <strong>Spam-Ordner</strong> nach. Ohne Bestätigung wird der Antrag nicht bearbeitet und automatisch gelöscht, du kannst dann einfach einen neuen stellen.</p>
        <p className="muted">Bitte überweise noch nichts. Den Beitrag zahlst du erst, wenn dein Antrag angenommen ist.</p>
      </section>
      <LegalLinks />
    </>
  )
}
