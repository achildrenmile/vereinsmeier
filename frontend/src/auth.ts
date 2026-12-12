import { UserManager, WebStorageStateStore, type User } from 'oidc-client-ts'
import { getConfig } from './config'

let manager: UserManager | null = null

export function userManager(): UserManager {
  if (!manager) {
    const c = getConfig()
    manager = new UserManager({
      authority: c.authority,
      client_id: c.clientId,
      redirect_uri: `${location.origin}/callback`,
      post_logout_redirect_uri: location.origin,
      response_type: 'code',
      scope: 'openid profile email',
      userStore: new WebStorageStateStore({ store: sessionStorage }),
      automaticSilentRenew: true,
    })
  }
  return manager
}

const RETURN_KEY = 'returnTo'

/**
 * Reduces a stored address to a path inside this app; anything else becomes "/".
 * The resolved path is checked as well: "/.//host" would turn into "//host", which browsers read as another origin.
 */
export function safeReturnPath(raw: string | null): string {
  if (!raw?.startsWith('/')) return '/'
  try {
    const url = new URL(raw, location.origin)
    if (url.origin !== location.origin || url.pathname.startsWith('//') || url.pathname === '/callback') return '/'
    return url.pathname + url.search
  } catch {
    return '/'
  }
}

/** Starts the login and remembers the opened page, e.g. the decision link from a mail. */
export function signIn() {
  sessionStorage.setItem(RETURN_KEY, location.pathname + location.search)
  return userManager().signinRedirect()
}

let callback: Promise<{ user: User | null; returnTo: string }> | null = null

/** Finishes the login once, even if the callback page renders twice. */
export function finishSignIn() {
  callback ??= (async () => {
    const returnTo = safeReturnPath(sessionStorage.getItem(RETURN_KEY))
    sessionStorage.removeItem(RETURN_KEY)
    const user = await userManager().signinRedirectCallback().catch(() => null)
    return { user, returnTo }
  })()
  return callback
}

export function roles(user: User | null): string[] {
  if (!user) return []
  const token = user.access_token.split('.')[1]
  try {
    const payload = JSON.parse(atob(token.replace(/-/g, '+').replace(/_/g, '/')))
    return payload?.realm_access?.roles ?? []
  } catch {
    return []
  }
}

export const isPraesidium = (r: string[]) => r.includes('praesident') || r.includes('vizepraesident')
export const isFinance = (r: string[]) => isPraesidium(r) || r.includes('kassier')
export const isFinanceRead = (r: string[]) => isFinance(r) || r.includes('rechnungspruefer')
export const isMember = (r: string[]) => r.includes('mitglied')
