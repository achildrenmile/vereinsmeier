import { userManager } from './auth'

export class ApiError extends Error {}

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
    await userManager().signinRedirect()
    throw new ApiError('Nicht angemeldet')
  }
  if (res.status === 403) {
    const err = await res.json().catch(() => null)
    throw new ApiError(err?.code === 'mfa_required' ? err.error : 'Keine Berechtigung')
  }
  if (!res.ok) {
    const err = await res.json().catch(() => null)
    throw new ApiError(err?.error ?? `Fehler ${res.status}`)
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

/** Opens a protected file (PDF, image) in a new tab. */
export async function openFile(url: string) {
  const user = await userManager().getUser()
  const res = await fetch(url, { headers: user ? { Authorization: `Bearer ${user.access_token}` } : {} })
  if (!res.ok) throw new ApiError(`Fehler ${res.status}`)
  window.open(URL.createObjectURL(await res.blob()), '_blank')
}

export const eur = (n: number | null | undefined) =>
  n == null ? '' : n.toLocaleString('de-AT', { style: 'currency', currency: 'EUR' })

export const date = (d: string | null | undefined) =>
  d ? new Date(d.length === 10 ? d + 'T00:00:00' : d).toLocaleDateString('de-AT') : ''

export const today = () => new Date().toISOString().slice(0, 10)
