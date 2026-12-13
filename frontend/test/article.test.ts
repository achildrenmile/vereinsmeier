import assert from 'node:assert/strict'
import { test } from 'node:test'
import { articleForPath, covers, fold, parseArticle, search, splitFrontMatter, type Article } from '../src/help/article.ts'

const file = (head: string, body = 'Text') => `---\n${head}\n---\n\n${body}\n`
const ok = (s: string) => { const p = parseArticle(s, 'x', 'builtin'); assert.ok(p.ok, p.ok ? '' : p.error); return p.ok ? p.article : null! }
const bad = (s: string, part: string) => { const p = parseArticle(s, 'x', 'builtin'); assert.ok(!p.ok); assert.match(p.ok ? '' : p.error, new RegExp(part)) }

test('front matter', () => {
  const a = ok(file('title: Mitglieder\nroles: [praesidium, kassier]\npage: /mitglieder\norder: 20\nvideo: /club/help/m.mp4', '## Ab'))
  assert.deepEqual([a.title, a.roles, a.page, a.order, a.video, a.body.trim()], ['Mitglieder', ['praesidium', 'kassier'], '/mitglieder', 20, '/club/help/m.mp4', '## Ab'])
  assert.equal(ok(file('title: "Erste Schritte"\nroles: mitglied\npage:\norder: 1')).page, null)
  assert.equal(ok(file('title: A\r\nroles: [mitglied]\r\npage: /\r\norder: 1').replaceAll('\n', '\r\n')).page, '/')
  assert.equal(splitFrontMatter('kein Kopf'), null)
})

test('broken front matter is refused with a reason', () => {
  bad('Text ohne Kopf', 'Kopf')
  bad(file('roles: [mitglied]\npage:\norder: 1'), 'title')
  bad(file('title: A\npage:\norder: 1'), 'roles')
  bad(file('title: A\nroles: [chef]\npage:\norder: 1'), 'chef')
  bad(file('title: A\nroles: []\npage:\norder: 1'), 'roles')
  bad(file('title: A\nroles: [mitglied]\norder: 1'), 'page fehlt')
  bad(file('title: A\nroles: [mitglied]\npage: javascript:x\norder: 1'), 'Pfad')
  bad(file('title: A\nroles: [mitglied]\npage:\n'), 'order')
  bad(file('title: A\nroles: [mitglied]\npage:\norder: bald'), 'order')
  bad(file('title: A\nroles: [mitglied]\npage:\norder: 1\nvideo: https://example.org/x.mp4'), 'video')
  bad(file('title: A\nroles: [mitglied]\npage:\norder: 1\nfarbe: rot'), 'farbe')
})

const a = (id: string, page: string | null, order = 10): Article => ({ id, title: id, roles: ['mitglied'], page, order, video: null, body: '', source: 'builtin' })

test('the article of a page: longest matching page wins, the start page matches only itself', () => {
  const list = [a('start', '/'), a('antraege', '/antraege'), a('antrag-detail', '/antraege/neu'), a('allgemein', null)]
  assert.equal(articleForPath(list, '/')?.id, 'start')
  assert.equal(articleForPath(list, '/antraege')?.id, 'antraege')
  assert.equal(articleForPath(list, '/antraege/')?.id, 'antraege')
  assert.equal(articleForPath(list, '/antraege/12')?.id, 'antraege')
  assert.equal(articleForPath(list, '/antraege/neu')?.id, 'antrag-detail')
  assert.equal(articleForPath(list, '/antraegerei'), null)
  assert.equal(articleForPath(list, '/unbekannt'), null)
  assert.ok(covers('/inventar', '/inventar/:id') && !covers('/', '/inventar') && covers('/', '/'))
})

test('search ignores case and umlauts, needs all words, title hits first', () => {
  const body: Record<string, string> = { a: 'Hier geht es um die Prüfung der Kassa.', b: 'Beiträge und Mahnungen', c: 'Prüfung' }
  const list = [a('a', null, 1), a('b', null, 2), { ...a('c', null, 3), title: 'Die Prüfung' }]
  const find = (q: string) => search(list, q, x => body[x.id]).map(x => x.id)
  assert.deepEqual(find('pruefung'), ['c', 'a'])
  assert.deepEqual(find('PRÜFUNG kassa'), ['c', 'a'].filter(x => x === 'a'))
  assert.deepEqual(find('beitrage'), ['b'])
  assert.deepEqual(find('nichts'), [])
  assert.deepEqual(find('  '), ['a', 'b', 'c'])
  assert.equal(fold('Straße'), fold('STRASSE'))
})
