import { Fragment, useEffect, useState } from 'react'
import { ApiError, publicRequest } from '../api'
import { ErrorBox, Field, LegalLinks, Logo } from '../ui'

type Data = {
  firstName: string | null; lastName: string | null; email: string | null; phone: string | null; callSign: string | null; birthDate: string | null
  street: string | null; postalCode: string | null; city: string | null; entryDate: string | null
}
type Info = {
  role: 'Person' | 'Guardian'; name: string; done: boolean; waitingForGuardian: boolean; data: Data | null; details: { label: string; value: string }[]
  declarations: { kind: 'Statutes' | 'Privacy' | 'Photo'; text: string; required: boolean; url: string | null }[]; textVersion: string; privacyInformation: number | null
}
const url = '/api/takeover-completion'
const readToken = () => location.hash.replace(/^#(token=)?/, '')

/** Public page behind the personal link (UC-T-04): somebody checks and completes the own data. */
export default function CompleteData() {
  const [token, setToken] = useState(readToken)
  useEffect(() => {
    // The token must not stay in the address bar or the history.
    const clear = () => { if (location.hash) history.replaceState(history.state, '', location.pathname) }
    const onHash = () => { const next = readToken(); if (next) setToken(next); clear() }
    clear()
    window.addEventListener('hashchange', onHash)
    return () => window.removeEventListener('hashchange', onHash)
  }, [])
  return (
    <>
      <section className="narrow card application">
        <Logo className="logo-big" />
        {token ? <Content key={token} token={token} /> : <>
          <h1>Link unvollständig</h1>
          <p>Bitte öffne den Link direkt aus der E-Mail. Wenn du diese Seite neu geladen hast, klick noch einmal auf den Link in der E-Mail.</p>
        </>}
      </section>
      <LegalLinks />
    </>
  )
}

function Content({ token }: { token: string }) {
  const [info, setInfo] = useState<Info | null>(null)
  const [error, setError] = useState<ApiError | null>(null)
  const [attempt, setAttempt] = useState(0)
  const [sent, setSent] = useState<'done' | 'guardian' | 'confirmed' | null>(null)
  useEffect(() => {
    let alive = true
    publicRequest<Info>('POST', `${url}/open`, { token }).then(i => alive && setInfo(i), e => alive && setError(e as ApiError))
    return () => { alive = false }
  }, [token, attempt])
  useEffect(() => { if (sent) window.scrollTo(0, 0) }, [sent])

  if (error && [400, 404, 410, 422].includes(error.status ?? 0)) return <div role="alert"><h1>Link abgelaufen oder ungültig</h1><p>{error.message}</p></div>
  if (!info) return error
    ? <><ErrorBox error={error.message} /><button className="secondary" onClick={() => { setError(null); setAttempt(a => a + 1) }}>Noch einmal versuchen</button></>
    : <p role="status">Daten werden geladen …</p>
  if (sent === 'confirmed' || (info.role === 'Guardian' && info.done))
    return <div role="status"><h1>Danke, bestätigt!</h1><p>Das Präsidium prüft die Angaben jetzt. Du musst nichts mehr tun.</p></div>
  if (sent === 'guardian' || info.waitingForGuardian && info.role === 'Person')
    return <div role="status"><h1>Fast fertig</h1><p>Jetzt fehlt noch die Bestätigung der erziehungsberechtigten Person. Sie bekommt dafür eine eigene E-Mail mit einem Link. Schaut auch im Spam-Ordner nach.</p></div>
  if (sent === 'done' || info.done)
    return <div role="status"><h1>Danke!</h1><p>Deine Angaben sind angekommen. Das Präsidium prüft sie und meldet sich, wenn etwas unklar ist.</p></div>
  return info.role === 'Guardian' ? <Guardian token={token} info={info} onDone={() => setSent('confirmed')} />
    : <Form token={token} info={info} data={info.data!} onDone={waiting => setSent(waiting ? 'guardian' : 'done')} />
}

function Guardian({ token, info, onDone }: { token: string; info: Info; onDone: () => void }) {
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const confirm = async () => {
    setBusy(true); setError(null)
    try { await publicRequest('POST', `${url}/confirm`, { token }); onDone() } catch (e) { setError((e as Error).message) } finally { setBusy(false) }
  }
  return <>
    <h1>Angaben als erziehungsberechtigte Person bestätigen</h1>
    <p><strong>{info.name}</strong> ist unter 18 und hat die eigenen Mitgliedsdaten ergänzt. Bitte prüfe sie.</p>
    <dl className="facts">{info.details.map(d => <Fragment key={d.label}><dt>{d.label}</dt><dd>{d.value}</dd></Fragment>)}</dl>
    <h2>Abgegebene Erklärungen</h2>
    <ul>{info.declarations.map(d => <li key={d.kind}>{d.text}</li>)}</ul>
    <p className="muted">Etwas stimmt nicht, oder du kennst die Person nicht? Dann bestätige nicht. Ohne Bestätigung werden die Angaben gelöscht.</p>
    <ErrorBox error={error} />
    <button disabled={busy} onClick={confirm}>{busy ? 'Wird bestätigt …' : 'Jetzt bestätigen'}</button>
  </>
}

const age = (birth: string) => {
  const [b, n] = [new Date(birth), new Date()]
  return n.getFullYear() - b.getFullYear() - (n.getMonth() < b.getMonth() || (n.getMonth() === b.getMonth() && n.getDate() < b.getDate()) ? 1 : 0)
}

function Form({ token, info, data, onDone }: { token: string; info: Info; data: Data; onDone: (waiting: boolean) => void }) {
  const [f, setF] = useState(() => Object.fromEntries(Object.entries(data).map(([k, v]) => [k, v ?? ''])) as Record<keyof Data, string>)
  const [guardian, setGuardian] = useState({ guardianName: '', guardianEmail: '' })
  const [given, setGiven] = useState<Record<string, boolean>>({})
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const set = (k: keyof Data) => ({ value: f[k], onChange: (e: { target: { value: string } }) => setF({ ...f, [k]: e.target.value }) })
  const minor = [f.birthDate, data.birthDate].some(b => b && age(b) < 18)

  const submit = async () => {
    setBusy(true); setError(null)
    try {
      const r = await publicRequest<{ waitingForGuardian: boolean }>('POST', `${url}/submit`, {
        token, ...f, birthDate: f.birthDate || null, entryDate: f.entryDate || null, ...(minor ? guardian : {}),
        statutesAccepted: !!given.Statutes, privacyAccepted: !!given.Privacy, photoConsent: !!given.Photo, textVersion: info.textVersion, privacyInformation: info.privacyInformation,
      })
      onDone(r.waitingForGuardian)
    } catch (e) { setError((e as Error).message) } finally { setBusy(false) }
  }

  return (
    <form onSubmit={e => { e.preventDefault(); void submit() }}>
      <h1>Deine Daten prüfen</h1>
      <p>Bitte prüfe, ob alles stimmt, und ergänze, was fehlt. Danach sieht sich das Präsidium deine Angaben an.</p>
      <div className="grid2">
        <Field label="Vorname"><input required maxLength={100} autoComplete="given-name" {...set('firstName')} /></Field>
        <Field label="Nachname"><input required maxLength={100} autoComplete="family-name" {...set('lastName')} /></Field>
        <Field label="Geburtsdatum"><input required type="date" autoComplete="bday" {...set('birthDate')} /></Field>
        <Field label="E-Mail-Adresse"><input required type="email" autoComplete="email" {...set('email')} /></Field>
        <Field label="Telefonnummer (freiwillig)"><input type="tel" autoComplete="tel" {...set('phone')} /></Field>
        <Field label="Rufzeichen (falls vorhanden)"><input maxLength={20} {...set('callSign')} /></Field>
      </div>
      <h2>Adresse</h2>
      <Field label="Straße und Hausnummer"><input required maxLength={200} autoComplete="street-address" {...set('street')} /></Field>
      <div className="grid2">
        <Field label="Postleitzahl"><input required maxLength={10} autoComplete="postal-code" {...set('postalCode')} /></Field>
        <Field label="Ort"><input required maxLength={100} autoComplete="address-level2" {...set('city')} /></Field>
      </div>
      <h2>Mitgliedschaft</h2>
      <Field label="Mitglied seit (nur wenn du das Datum kennst)"><input type="date" {...set('entryDate')} /></Field>
      {minor && <>
        <h2>Erziehungsberechtigte Person</h2>
        <p>Du bist unter 18. Deshalb muss eine erziehungsberechtigte Person deine Angaben bestätigen. Sie bekommt dafür eine eigene E-Mail.</p>
        <Field label="Name"><input required maxLength={100} value={guardian.guardianName} onChange={e => setGuardian({ ...guardian, guardianName: e.target.value })} /></Field>
        <Field label="E-Mail-Adresse (nicht deine eigene)"><input required type="email" value={guardian.guardianEmail} onChange={e => setGuardian({ ...guardian, guardianEmail: e.target.value })} /></Field>
      </>}
      <h2>Erklärungen</h2>
      {info.declarations.map(d => (
        <div key={d.kind} className="declaration">
          <label className="check"><input type="checkbox" required={d.required} checked={!!given[d.kind]} onChange={e => setGiven({ ...given, [d.kind]: e.target.checked })} />
            <span>{d.text}{!d.required && <span className="muted"> (freiwillig)</span>}</span></label>
          {d.url && <a href={d.url} target="_blank" rel="noopener">{d.kind === 'Statutes' ? 'Statuten lesen' : 'Datenschutzinformation lesen'}</a>}
        </div>
      ))}
      <ErrorBox error={error} />
      <button disabled={busy}>{busy ? 'Wird gesendet …' : 'Angaben absenden'}</button>
    </form>
  )
}
