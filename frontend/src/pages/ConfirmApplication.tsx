import { Fragment, useEffect, useState } from 'react'
import { ApiError, publicRequest } from '../api'
import { useFormOpen, type ApplicationStatus, type DeclarationKind } from '../applications/model'
import { ErrorBox, LegalLinks, BrandGroup } from '../ui'

type Info = {
  role: 'Applicant' | 'Guardian'; applicantName: string; confirmed: boolean; declarations: { kind: DeclarationKind; text: string }[]
  /** What was entered; empty after the confirmation, like the name and the declarations. */
  details: { label: string; value: string }[]
}
type Result = { status: ApplicationStatus; waitingForGuardian: boolean }

/** The link carries the token as "#<token>" or "#token=<token>". */
const readToken = () => location.hash.replace(/^#(token=)?/, '')

/** Public confirmation page (double opt-in): nothing is confirmed without the click. */
export default function ConfirmApplication() {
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
        <BrandGroup big />
        {token ? <Confirmation key={token} token={token} />
          : <>
            <h1>Link unvollständig</h1>
            <p>Bitte öffne den Link direkt aus der E-Mail. Wenn du diese Seite neu geladen hast, klick noch einmal auf den Link in der E-Mail.</p>
          </>}
      </section>
      <LegalLinks />
    </>
  )
}

function Confirmation({ token }: { token: string }) {
  const formOpen = useFormOpen()
  const [info, setInfo] = useState<Info | null>(null)
  const [result, setResult] = useState<Result | null>(null)
  const [error, setError] = useState<ApiError | null>(null)
  const [busy, setBusy] = useState(false)
  const [attempt, setAttempt] = useState(0)

  useEffect(() => {
    let alive = true
    publicRequest<Info>('POST', '/api/applications/confirmation', { token })
      .then(i => alive && setInfo(i), e => alive && setError(e as ApiError))
    return () => { alive = false }
  }, [token, attempt])

  const confirm = async () => {
    setBusy(true)
    setError(null)
    try { setResult(await publicRequest<Result>('POST', '/api/applications/confirm', { token })) } catch (e) { setError(e as ApiError) } finally { setBusy(false) }
  }

  if (result) return <Done guardian={info?.role === 'Guardian'} result={result} />
  if (error && [400, 404, 410, 422].includes(error.status ?? 0))
    return (
      <div role="alert">
        <h1>Link abgelaufen oder ungültig</h1>
        <p>{error.message}</p>
        <p>Ein Antrag, der nicht rechtzeitig bestätigt wird, wird automatisch gelöscht. {formOpen ? <>Du kannst jederzeit <a className="tap" href="/antrag">einen neuen stellen</a>.</> : 'Melde dich bitte beim Verein, wenn du weiterhin Mitglied werden möchtest.'}</p>
      </div>
    )
  if (!info)
    return error
      ? <><ErrorBox error={error.message} /><button className="secondary" onClick={() => { setError(null); setAttempt(a => a + 1) }}>Noch einmal versuchen</button></>
      : <p role="status">Antrag wird geladen …</p>
  if (info.confirmed)
    return <>
      <h1>Schon bestätigt</h1>
      <p>Du hast den Antrag über diesen Link schon bestätigt und musst nichts mehr tun.</p>
    </>

  const guardian = info.role === 'Guardian'
  return (
    <>
      <h1>{guardian ? 'Antrag als erziehungsberechtigte Person bestätigen' : 'Mitgliedsantrag bestätigen'}</h1>
      {guardian
        ? <p><strong>{info.applicantName}</strong> ist unter 18 und möchte Mitglied werden. Mit deiner Bestätigung stimmst du als erziehungsberechtigte Person dem Antrag zu.</p>
        : <p>Du bestätigst den Mitgliedsantrag von <strong>{info.applicantName}</strong> und dass diese E-Mail-Adresse dir gehört.</p>}
      {info.details.length > 0 && <>
        <h2>Angaben im Antrag</h2>
        <p>Bitte prüfe, ob alles stimmt. Bestätige nicht, wenn jemand anderer diese Daten eingegeben hat.</p>
        <dl className="facts">{info.details.map(d => <Fragment key={d.label}><dt>{d.label}</dt><dd>{d.value}</dd></Fragment>)}</dl>
      </>}
      {info.declarations.length > 0 && <>
        <h2>Abgegebene Erklärungen</h2>
        <ul>{info.declarations.map(d => <li key={d.kind}>{d.text}</li>)}</ul>
      </>}
      <p className="muted">Etwas stimmt nicht? {guardian ? 'Dann bestätige nicht und bitte die antragstellende Person, den Antrag neu zu stellen.' : formOpen ? <>Dann <a href="/antrag">stelle den Antrag neu</a>; er ersetzt diesen.</> : 'Dann melde dich bitte beim Verein.'} Du kennst diesen Antrag nicht? Dann schließ die Seite einfach. Ohne Bestätigung wird er automatisch gelöscht.</p>
      <ErrorBox error={error?.message ?? null} />
      <button disabled={busy} onClick={confirm}>{busy ? 'Wird bestätigt …' : 'Jetzt bestätigen'}</button>
    </>
  )
}

function Done({ guardian, result }: { guardian: boolean; result: Result }) {
  return (
    <div role="status">
      <h1>Danke, bestätigt!</h1>
      {result.waitingForGuardian
        ? <p>Jetzt fehlt noch die Bestätigung der erziehungsberechtigten Person. Sie bekommt dafür eine eigene E-Mail mit einem Link. Bitte erinnere sie daran und schaut auch im Spam-Ordner nach.</p>
        : result.status === 'Unconfirmed'
          ? <p>Jetzt fehlt noch die Bestätigung {guardian ? 'der antragstellenden Person über ihren eigenen Link' : 'der zweiten Person'}.</p>
          : <p>Der Antrag ist vollständig und liegt beim Präsidium. Die Entscheidung kommt per E-Mail.</p>}
      <p className="muted">Bitte überweise noch nichts. Der Beitrag ist erst nach der Aufnahme fällig.</p>
    </div>
  )
}
