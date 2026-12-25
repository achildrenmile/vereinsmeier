import assert from 'node:assert/strict'
import { test } from 'node:test'
import { check, routesOf, strayPaths } from '../scripts/check-help.ts'

const doc = (page: string, extra = '', body = 'Text') => `---\ntitle: T\nroles: [praesidium]\npage: ${page}\norder: 1\n${extra}---\n\n${body}\n`

test('routes are read from App.tsx, wildcards and parameters stay', () => {
  const src = '<Route path="/" element={a} />\n<Route path="/funktionen/*" element={b} /><Route path="/antraege/:id" element={c} />\n<Route key={p} path={p} />'
  assert.deepEqual(routesOf(src), ['/', '/funktionen', '/antraege/:id'])
})

test('a page without an article fails and names the page', () => {
  const r = check({ 'start.md': doc('/') }, [], ['/', '/mitglieder'])
  assert.equal(r.errors.length, 1)
  assert.match(r.errors[0], /\/mitglieder has no help article/)
  assert.match(r.errors[0], /TEMPLATE\.md\.txt/)
})

test('an article of a parent page covers its sub-pages, a new article covers a new page', () => {
  assert.deepEqual(check({ 'a.md': doc('/antraege') }, [], ['/antraege', '/antraege/:id']).errors, [])
  assert.equal(check({ 'a.md': doc('/antraege') }, [], ['/antraege', '/neu']).errors.length, 1)
  assert.deepEqual(check({ 'a.md': doc('/antraege'), 'neu.md': doc('/neu') }, [], ['/antraege', '/neu']).errors, [])
})

test('broken articles, missing images, missing alt text, bad file names and dead links are reported', () => {
  const files = {
    'kaputt.md': 'kein Kopf',
    'Gross.md': doc('/a'),
    'bild.md': doc('/b', '', '![](img/da.webp) ![Beschreibung](img/fehlt.webp) ![Ok](img/da.webp)'),
    'link.md': doc('/c', '', '[x](/hilfe/gibt-es-nicht) [y](/hilfe/bild)'),
  }
  const e = check(files, ['da.webp'], ['/b', '/c']).errors.join('\n')
  assert.match(e, /kaputt\.md: Der Kopf/)
  assert.match(e, /Gross\.md: use a file name/)
  assert.match(e, /bild\.md: image img\/da\.webp has no alt text/)
  assert.match(e, /bild\.md: image img\/fehlt\.webp does not exist/)
  assert.match(e, /link\.md: link \/hilfe\/gibt-es-nicht points to no article/)
  assert.doesNotMatch(e, /\/hilfe\/bild points/)
})

test('a public page needs an article for everybody, which leads nowhere behind the login', () => {
  const open = (page: string, body = 'Text') => doc(page, '', body).replace('[praesidium]', '[oeffentlich]')
  assert.match(check({ 'a.md': doc('/antrag') }, [], [], undefined, ['/antrag']).errors.join(), /public page \/antrag has no help article/)
  assert.deepEqual(check({ 'a.md': open('/antrag') }, [], [], undefined, ['/antrag']).errors, [])
  assert.equal(check({ 'a.md': open('/x') }, [], ['/x'], undefined, []).errors.length, 1, 'a public article does not cover a page behind the login')
  assert.match(check({ 'a.md': open('/antrag', '[x](/mitglieder) [y](/antrag)') }, [], [], undefined, ['/antrag']).errors.join(), /link \/mitglieder leads behind the login/)
  assert.match(check({ 'a.md': doc('/antrag').replace('[praesidium]', '[oeffentlich, praesidium]') }, [], []).errors.join(), /steht allein/)
})

test('App.tsx does not decide on a public page by itself', () => {
  assert.deepEqual(strayPaths("if (path === '/callback') return a"), [])
  assert.deepEqual(strayPaths("if (path === '/neu') return a"), ['/neu'])
})
