import { WebStorageStateStore, type UserManagerSettings } from 'oidc-client-ts'

/** The app is German only, so the login provider is asked for its German pages (OIDC `ui_locales`). */
export const UI_LOCALE = 'de'

/** Extra parameters for the logout request; the provider's logout page speaks the language as well. */
export const signoutArgs = { extraQueryParams: { ui_locales: UI_LOCALE } }

/**
 * Settings for the login. `ui_locales` is a setting, not an argument of one redirect: first sign-in, sign-in after an
 * expired session and the second-factor sign-in all pass through the same manager and so ask for German.
 */
export function oidcSettings(c: { authority: string; clientId: string }, origin: string, store: Storage): UserManagerSettings {
  return {
    authority: c.authority,
    client_id: c.clientId,
    redirect_uri: `${origin}/callback`,
    post_logout_redirect_uri: origin,
    response_type: 'code',
    scope: 'openid profile email',
    ui_locales: UI_LOCALE,
    userStore: new WebStorageStateStore({ store }),
    automaticSilentRenew: true,
  }
}
