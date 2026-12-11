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
