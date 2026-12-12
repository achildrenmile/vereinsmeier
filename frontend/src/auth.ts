import { useSyncExternalStore } from 'react'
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
  sessionStorage.removeItem(TRIED_KEY)
  return redirect()
}

function redirect(args?: { acr_values: string; prompt?: string }) {
  sessionStorage.setItem(RETURN_KEY, location.pathname + location.search)
  return userManager().signinRedirect(args)
}

/** Name of the level that the login gives after a code from the authenticator app (deploy/keycloak/configure-level.sh). */
const LEVEL = 'mfa'
const TRIED_KEY = 'secondFactorTried'
let levelMissing = false
const levelListeners = new Set<() => void>()

/** Called when the API refuses a request because the login was without the second factor. */
export function reportLevelMissing() {
  levelMissing = true
  levelListeners.forEach(l => l())
}

export const useLevelMissing = () =>
  useSyncExternalStore(l => { levelListeners.add(l); return () => levelListeners.delete(l) }, () => levelMissing)

/** True if the person already signed in again in this tab and the level is still missing. */
export const levelTried = () => sessionStorage.getItem(TRIED_KEY) !== null

/**
 * Signs in again with the second factor. Only ever started by a click, so it cannot loop. The first time the login
 * provider asks only for what is missing (nothing, if another tab already did it); after that for everything.
 */
export function signInWithSecondFactor() {
  const prompt = levelTried() ? 'login' : undefined
  sessionStorage.setItem(TRIED_KEY, '1')
  return redirect({ acr_values: LEVEL, prompt })
}

let callback: Promise<{ user: User | null; returnTo: string }> | null = null

/** Finishes the login once, even if the callback page renders twice. */
export function finishSignIn() {
  callback ??= (async () => {
    const returnTo = safeReturnPath(sessionStorage.getItem(RETURN_KEY))
    sessionStorage.removeItem(RETURN_KEY)
    const user = await userManager().signinRedirectCallback().catch(() => null)
    if (claims(user)?.acr === LEVEL) sessionStorage.removeItem(TRIED_KEY)
    return { user, returnTo }
  })()
  return callback
}

/** What the access token says; only for the display, the API checks the token itself. */
function claims(user: User | null): { acr?: string; realm_access?: { roles?: string[] } } | null {
  if (!user) return null
  const token = user.access_token.split('.')[1]
  try {
    return JSON.parse(atob(token.replace(/-/g, '+').replace(/_/g, '/')))
  } catch {
    return null
  }
}

export const roles = (user: User | null): string[] => claims(user)?.realm_access?.roles ?? []

export const isPraesidium = (r: string[]) => r.includes('praesident') || r.includes('vizepraesident')
export const isFinance = (r: string[]) => isPraesidium(r) || r.includes('kassier')
export const isFinanceRead = (r: string[]) => isFinance(r) || r.includes('rechnungspruefer')
export const isMember = (r: string[]) => r.includes('mitglied')
