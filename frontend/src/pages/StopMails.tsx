import { useEffect, useState } from 'react'
import { ApiError, publicRequest } from '../api'
import { ErrorBox, LegalLinks, Logo } from '../ui'

type StopLink = { kind: 'Information' | 'Advertising'; stopped: boolean }

const readToken = () => location.hash.slice(1)

/** Public page of the link in circular mails (UC-N-01): switches such mails off after a click, without login. */
export default function StopMails({ club }: { club: string }) {
  const [token, setToken] = useState(readToken)
  const [link, setLink] = useState<StopLink | null>(null)
  const [done, setDone] = useState(false)
  const [error, setError] = useState<ApiError | null>(null)
  const [busy, setBusy] = useState(false)

  useEffect(() => {
    // The token must not stay in the address bar or the history.
    const clear = () => { if (location.hash) history.replaceState(history.state, '', location.pathname) }
    const onHash = () => { const next = readToken(); if (next) { setToken(next); setLink(null); setDone(false); setError(null) } clear() }
    clear()
    window.addEventListener('hashchange', onHash)
    return () => window.removeEventListener('hashchange', onHash)
  }, [])
  useEffect(() => {
    if (!token) return
    let alive = true
    publicRequest<StopLink>('POST', '/api/mail-preferences/link', { token }).then(l => alive && setLink(l), e => alive && setError(e as ApiError))
    return () => { alive = false }
  }, [token])

  const stop = async () => {
    setBusy(true)
    setError(null)
    try { setLink(await publicRequest<StopLink>('POST', '/api/mail-preferences/stop', { token })); setDone(true) } catch (e) { setError(e as ApiError) } finally { setBusy(false) }
  }
  const ads = link?.kind === 'Advertising'
  const notices = <p>Einladungen zur Generalversammlung, Beitragsvorschreibungen und andere notwendige Mitteilungen bekommst du weiterhin.</p>
  return (
    <>
      <section className="narrow card application">
        <Logo className="logo-big" />
        {!token || error?.status === 422
          ? <><h1>Link unvollständig oder ungültig</h1><p>Bitte öffne den Link direkt aus der E-Mail. Du kannst die Einstellung auch nach der Anmeldung unter <a href="/mein-bereich">Mein Bereich</a> ändern oder dem Verein schreiben.</p></>
          : !link ? error ? <ErrorBox error={error.message} /> : <p role="status">Wird geladen …</p>
            : link.stopped
              ? <div role="status"><h1>{done ? 'Erledigt' : 'Schon abbestellt'}</h1>
                <p>{ads ? `${club} schickt an diese Adresse keine Werbung mehr.` : `${club} schickt an diese Adresse keine Vereinsinformationen mehr.`}</p>{notices}
                <p className="muted">Wieder einschalten kannst du sie nach der Anmeldung unter <a href="/mein-bereich">Mein Bereich</a>.</p></div>
              : <><h1>{ads ? 'Keine Werbung mehr' : 'Vereinsinformationen abbestellen'}</h1>
                <p>{ads ? `Du widerrufst damit die Einwilligung zu Werbung von ${club}.` : `Du bekommst dann keine Rundschreiben von ${club} über Treffen, Kurse und das Vereinsleben mehr.`} Das gilt für alle Personen, an die diese E-Mail gerichtet war.</p>{notices}
                <ErrorBox error={error?.message ?? null} />
                <button disabled={busy} onClick={stop}>{ads ? 'Einwilligung widerrufen' : 'Jetzt abbestellen'}</button></>}
      </section>
      <LegalLinks />
    </>
  )
}
