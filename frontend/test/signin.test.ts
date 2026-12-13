import assert from 'node:assert/strict'
import { test } from 'node:test'
import { OidcClient } from 'oidc-client-ts'
import { oidcSettings, signoutArgs } from '../src/signin.ts'

const memory = (): Storage => {
  const m = new Map<string, string>()
  return { getItem: k => m.get(k) ?? null, setItem: (k, v) => void m.set(k, v), removeItem: k => void m.delete(k), clear: () => m.clear(), key: () => null, get length() { return m.size } }
}
const client = () => new OidcClient({
  ...oidcSettings({ authority: 'https://id.example.test/realms/demo', clientId: 'demo-app' }, 'https://app.example.test', memory()),
  metadata: { issuer: 'https://id.example.test/realms/demo', authorization_endpoint: 'https://id.example.test/auth', end_session_endpoint: 'https://id.example.test/logout' },
})

test('the authorization request asks for German', async () => {
  const request = await client().createSigninRequest({ state: {} })
  assert.equal(new URL(request.url).searchParams.get('ui_locales'), 'de')
})

test('the second-factor request keeps asking for German', async () => {
  const request = await client().createSigninRequest({ state: {}, acr_values: 'mfa', prompt: 'login' })
  const q = new URL(request.url).searchParams
  assert.equal(q.get('ui_locales'), 'de')
  assert.equal(q.get('acr_values'), 'mfa')
})

test('the logout request asks for German', async () => {
  const request = await client().createSignoutRequest(signoutArgs)
  assert.equal(new URL(request.url).searchParams.get('ui_locales'), 'de')
})
