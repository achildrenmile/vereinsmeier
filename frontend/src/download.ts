import { ApiError } from './api'
import { userManager } from './auth'

/** Downloads a protected file under its server-side name. */
export async function download(url: string) {
  const user = await userManager().getUser()
  const res = await fetch(url, { headers: user ? { Authorization: `Bearer ${user.access_token}` } : {} })
  if (!res.ok) throw new ApiError((await res.json().catch(() => null))?.error ?? `Fehler ${res.status}`)
  const name = /filename="?([^";]+)"?/.exec(res.headers.get('content-disposition') ?? '')?.[1] ?? 'datenauskunft.json'
  const a = document.createElement('a')
  a.href = URL.createObjectURL(await res.blob())
  a.download = name
  a.click()
  URL.revokeObjectURL(a.href)
}
