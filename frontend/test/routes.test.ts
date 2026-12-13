import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { test } from 'node:test'

const routes = [...readFileSync(new URL('../src/App.tsx', import.meta.url), 'utf8').matchAll(/<Route path="([^"]+)" element=\{(only\()?/g)]

test('pages that a member without a function may open are not guarded', () => {
  // Mails link to /aufgaben: the responsible person can be a member without a function.
  for (const path of ['/', '/mein-bereich', '/aufgaben']) {
    const route = routes.find(r => r[1] === path)
    assert.ok(route, `${path} is missing`)
    assert.equal(route[2], undefined, `${path} is closed for members`)
  }
})

test('pages for functions say whom they are for', () => {
  for (const path of ['/mitglieder', '/rundschreiben/*', '/uebergabe/*', '/papierarchiv', '/kassa', '/einstellungen'])
    assert.equal(routes.find(r => r[1] === path)?.[2], 'only(', `${path} has no guard`)
})
