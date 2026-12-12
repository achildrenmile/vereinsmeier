import { useCallback, useEffect, useRef, useState, type ReactNode } from 'react'
import { publicRequest } from './api'
import { emblemUrl, getConfig, logoUrl } from './config'

/** Loads data on mount and on reload(); returns [data, error, reload]. */
export function useLoad<T>(load: () => Promise<T>, deps: unknown[] = []): [T | null, string | null, () => void] {
  const [data, setData] = useState<T | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [tick, setTick] = useState(0)
  // eslint-disable-next-line react-hooks/exhaustive-deps
  const run = useCallback(load, deps)
  const shown = useRef<typeof run>(null)
  useEffect(() => {
    let alive = true
    run().then(d => { if (alive) { shown.current = run; setData(d); setError(null) } }).catch(e => {
      if (!alive) return
      // Data of another year or member must not stay under the new heading.
      if (shown.current !== run) setData(null)
      setError(String(e.message ?? e))
    })
    return () => { alive = false }
  }, [run, tick])
  return [data, error, () => setTick(t => t + 1)]
}

/** Runs an action, shows its error, then calls done(). */
export function useAction(done?: () => void): [(fn: () => Promise<unknown>) => Promise<void>, string | null, boolean] {
  const [error, setError] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)
  const run = async (fn: () => Promise<unknown>) => {
    setBusy(true)
    setError(null)
    try { await fn(); done?.() } catch (e) { setError(String((e as Error).message ?? e)) } finally { setBusy(false) }
  }
  return [run, error, busy]
}

export const ErrorBox = ({ error }: { error: string | null }) => (error ? <div className="error" role="alert">{error}</div> : null)

export const Field = ({ label, children }: { label: string; children: ReactNode }) => (
  <label className="field"><span>{label}</span>{children}</label>
)

export const Card = ({ title, children, actions }: { title?: string; children: ReactNode; actions?: ReactNode }) => (
  <section className="card">
    {(title || actions) && <header><h2>{title}</h2><div>{actions}</div></header>}
    {children}
  </section>
)

export const Badge = ({ children, tone = 'neutral' }: { children: ReactNode; tone?: 'ok' | 'warn' | 'bad' | 'neutral' }) => (
  <span className={`badge ${tone}`}>{children}</span>
)

/**
 * Logo, club name and emblem as one group (logo left, emblem right, both decorative: the name is text). Without images
 * only the name shows. `big`: larger and centred, for the pages before login and the public pages.
 */
/** True if the corner pixel of the image is opaque: only then the app rounds the corners (a logo with its own rounded, transparent corners is left alone). */
function useOpaqueCorners(src: string | null) {
  const [opaque, setOpaque] = useState(false)
  useEffect(() => {
    setOpaque(false)
    if (!src) return
    const img = new Image()
    img.onload = () => {
      try {
        const c = document.createElement('canvas')
        c.width = c.height = 1
        const ctx = c.getContext('2d')
        ctx?.drawImage(img, 0, 0, 1, 1)
        setOpaque((ctx?.getImageData(0, 0, 1, 1).data[3] ?? 0) > 250)
      } catch { /* not readable: leave the image as it is */ }
    }
    img.src = src
  }, [src])
  return opaque
}

export const BrandGroup = ({ big, heading }: { big?: boolean; heading?: boolean }) => {
  const logo = logoUrl(), emblem = emblemUrl(), name = getConfig().clubName
  const round = useOpaqueCorners(logo)
  return (
    <div className={big ? 'brand-group big' : 'brand-group'}>
      {logo && <img className={round ? 'brand-logo round' : 'brand-logo'} src={logo} alt="" />}
      {name && (heading ? <h1 className="brand-name">{name}</h1> : <strong className="brand-name">{name}</strong>)}
      {emblem && <img className="brand-emblem" src={emblem} alt="" />}
    </div>
  )
}

/** The club logo from the configuration; renders nothing if none is set. */
export const Logo = ({ className }: { className?: string }) => {
  const src = logoUrl()
  return src ? <img className={className ?? 'logo'} src={src} alt="" /> : null
}

/**
 * Imprint and privacy links, shown on every page (also without login). The privacy information published in the app
 * comes first; the configured link is used until there is one, or if the server does not answer.
 */
export const LegalLinks = () => {
  const config = getConfig()
  const [published] = useLoad(() => publicRequest<{ url: string | null }>('GET', '/api/privacy-information/link'))
  const imprintUrl = config.imprintUrl
  const privacyUrl = published?.url ?? config.privacyUrl
  if (!imprintUrl && !privacyUrl) return null
  return (
    <footer className="legal">
      {imprintUrl && <a href={imprintUrl} target="_blank" rel="noopener">Impressum</a>}
      {privacyUrl && <a href={privacyUrl} target="_blank" rel="noopener">Datenschutz</a>}
    </footer>
  )
}
