import { reportLevelMissing, signIn, userManager } from './auth'

export class ApiError extends Error {
  /** HTTP status; undefined when no answer arrived. */
  status?: number
  constructor(message: string, status?: number) {
    super(message)
    this.status = status
  }
}

/** Only refusals that tell the user what to do are shown as they are. */
const refusal = (err: { code?: string; error?: string } | null) => {
  if (err?.code === 'mfa_required') reportLevelMissing()
  return (err?.code === 'mfa_required' || err?.code === 'auditor_term') && err.error ? err.error : 'Keine Berechtigung'
}

async function request<T>(method: string, url: string, body?: unknown): Promise<T> {
  const user = await userManager().getUser()
  const headers: Record<string, string> = {}
  if (user) headers.Authorization = `Bearer ${user.access_token}`
  let payload: BodyInit | undefined
  if (body instanceof FormData) payload = body
  else if (body !== undefined) {
    headers['Content-Type'] = 'application/json'
    payload = JSON.stringify(body)
  }
  const res = await fetch(url, { method, headers, body: payload })
  if (res.status === 401) {
    await signIn()
    throw new ApiError('Nicht angemeldet')
  }
  if (res.status === 403) {
    const err = await res.json().catch(() => null)
    throw new ApiError(refusal(err))
  }
  if (!res.ok) {
    const err = await res.json().catch(() => null)
    throw new ApiError(err?.error ?? (res.status >= 502 && res.status <= 504
      ? 'Der Server ist gerade nicht erreichbar. Bitte versuche es in ein paar Minuten noch einmal.' : `Das hat nicht geklappt (Fehler ${res.status}).`), res.status)
  }
  if (res.status === 204) return undefined as T
  const type = res.headers.get('content-type') ?? ''
  return (type.includes('json') ? res.json() : res.text()) as Promise<T>
}

export const api = {
  get: <T,>(url: string) => request<T>('GET', url),
  post: <T,>(url: string, body?: unknown) => request<T>('POST', url, body ?? {}),
  put: <T,>(url: string, body?: unknown) => request<T>('PUT', url, body),
  del: <T,>(url: string) => request<T>('DELETE', url),
}

/** Request from a public page: no login, no token and no redirect to the login. */
export async function publicRequest<T>(method: 'GET' | 'POST', url: string, body?: unknown): Promise<T> {
  const res = await fetch(url, {
    method,
    ...(body !== undefined && { headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) }),
  }).catch(() => { throw new ApiError('Keine Verbindung zum Server. Bitte prüfe deine Internetverbindung und versuche es noch einmal.') })
  const data = await res.json().catch(() => null)
  if (res.ok) return data as T
  throw new ApiError(
    data?.error ?? (res.status === 429 ? 'Zu viele Anfragen von deinem Anschluss. Bitte versuche es später noch einmal.'
      : res.status === 413 ? 'Die hochgeladene Datei ist zu groß.' : `Das hat leider nicht geklappt (Fehler ${res.status}). Bitte versuche es später noch einmal.`),
    res.status)
}

async function fetchFile(url: string) {
  const user = await userManager().getUser()
  const res = await fetch(url, { headers: user ? { Authorization: `Bearer ${user.access_token}` } : {} })
  if (res.status === 403) throw new ApiError(refusal(await res.json().catch(() => null)))
  if (!res.ok) throw new ApiError(`Fehler ${res.status}`)
  return res
}

/** A protected file of the help (video, subtitles) as a response; the caller makes an object URL from it and revokes it. */
export const fetchMedia = (url: string) => fetchFile(url)

/** Downloads a protected file under its server-side name. */
export async function download(url: string, fallbackName: string) {
  const res = await fetchFile(url)
  const name = /filename="?([^";]+)"?/.exec(res.headers.get('content-disposition') ?? '')?.[1] ?? fallbackName
  const a = document.createElement('a')
  a.href = URL.createObjectURL(await res.blob())
  a.download = name
  a.click()
  URL.revokeObjectURL(a.href)
}

/** Loads a protected image as a local object URL for an img element; the caller revokes it. */
export async function imageUrl(url: string) {
  const blob = await (await fetchFile(url)).blob()
  if (!/^image\/(jpeg|png)$/.test(blob.type)) throw new ApiError('Dieser Dateityp kann nicht angezeigt werden.')
  return URL.createObjectURL(blob)
}

/** Opens a protected file (PDF, image) in a new tab. */
export async function openFile(url: string) {
  const res = await fetchFile(url)
  const blob = await res.blob()
  // A blob page runs in this app's origin, so an uploaded file must never open as a web page.
  if (/html|xml/i.test(blob.type)) throw new ApiError('Dieser Dateityp kann nicht angezeigt werden.')
  window.open(URL.createObjectURL(blob), '_blank')
}

export const eur = (n: number | null | undefined) =>
  n == null ? '' : n.toLocaleString('de-AT', { style: 'currency', currency: 'EUR' })

export const date = (d: string | null | undefined) =>
  d ? new Date(d.length === 10 ? d + 'T00:00:00' : d).toLocaleDateString('de-AT') : ''

/** Local calendar day as yyyy-mm-dd (toISOString would be yesterday shortly after midnight). */
export const today = () => new Date().toLocaleDateString('sv-SE')
