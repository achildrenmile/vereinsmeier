// Layout test (UC-D-04): every page at 360, 768 and 1280 px has no horizontal page scrolling, its actions are reachable,
// the navigation works and the browser console shows no error. Runs against the built app with recorded API answers:
//   npm run build && npm run test:layout            [-- --only /mitglieder,/antrag] [--shots <directory>]
// New answers (after a page calls something new): start the dev stack with invented data (README, "Layout test"), then
//   npm run test:layout -- --record http://localhost:5173
// CHROMIUM sets the browser binary (default /usr/bin/chromium).
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { dirname, join } from 'node:path'
import { fileURLToPath } from 'node:url'
import { Browser, signIn, sleep } from '../../help/tools/cdp.mjs'
import { routesOf } from '../../scripts/check-help.ts'
import { CLIENT_ID, mockServer } from './mock-server.mjs'

const here = dirname(fileURLToPath(import.meta.url)), frontend = join(here, '..', '..')
const arg = name => { const i = process.argv.indexOf('--' + name); return i > 0 ? process.argv[i + 1] : undefined }
const record = arg('record'), shots = arg('shots'), only = arg('only')?.split(',')

const SIZES = [[360, 740], [768, 1024], [1280, 800]]
const ROLES = ['praesident', 'vizepraesident', 'kassier', 'rechnungspruefer', 'mitglied']
const recordedFile = join(here, 'fixtures.json')
/** Answers of the pages without login, written by hand: the token pages need states that a recording cannot produce twice. */
const publicFixtures = JSON.parse(readFileSync(join(here, 'public-fixtures.json'), 'utf8'))
const recorded = record ? {} : JSON.parse(readFileSync(recordedFile, 'utf8'))
const fixtures = { ...recorded, ...publicFixtures }

const routesIn = file => routesOf(readFileSync(join(frontend, 'src', file), 'utf8'))
const publicRoutes = routesIn('PublicRoutes.tsx')
const firstId = list => { const b = list?.body, a = Array.isArray(b) ? b : Object.values(b ?? {}).find(Array.isArray); return a?.[0]?.id }
/** Example addresses for routes with a parameter. A new parameter route needs a line here, the test says so. */
const examples = answers => ({
  '/antraege/:id': [`/antraege/${firstId(answers['GET /api/membership-applications'])}`],
  '/inventar/:id': [`/inventar/${firstId(answers['GET /api/inventory'])}`],
  '/hilfe/:id': ['/hilfe/mitglieder', '/hilfe/uebersicht'],
  '/datenschutzinformation/:number': ['/datenschutzinformation/1'],
})
/** Pages that no link in the menu or in a tab bar leads to, and the token pages with their token. */
const extras = { '/rundschreiben': ['/rundschreiben/neu'], '/antrag/bestaetigen': ['/antrag/bestaetigen#t'], '/meine-angaben': ['/meine-angaben#t'], '/abmelden': ['/abmelden#t'] }

function pages(answers) {
  const all = [], byExample = examples(answers)
  for (const [route, open] of [...routesIn('App.tsx').map(r => [r, false]), ...publicRoutes.map(r => [r, true])]) {
    let paths = route.includes(':') ? byExample[route] : [route]
    if (!paths || paths.some(p => p.endsWith('/undefined'))) if (only) continue; else throw new Error(`No example address for the route ${route}: add it to examples() in test/layout/layout.mjs (and to the recorded data).`)
    if (extras[route]) paths = route.startsWith('/rundschreiben') ? [...paths, ...extras[route]] : extras[route]
    for (const path of paths) all.push({ path, open })
  }
  return all.filter(p => !only || only.includes(p.path.replace(/#.*/, '')))
}

/** Runs in the page: what sticks out of the given width. Content of a box that scrolls sideways by itself is fine. */
const problemsAt = width => `(() => {
  const out = [], name = e => e.tagName.toLowerCase() + (e.className && typeof e.className === 'string' ? '.' + e.className.trim().split(/\\s+/).join('.') : '') + ' "' + (e.innerText || e.getAttribute('aria-label') || e.name || e.type || '').trim().slice(0, 40) + '"'
  const scrolls = e => { for (let p = e.parentElement; p && p !== document.body; p = p.parentElement) if (/(auto|scroll)/.test(getComputedStyle(p).overflowX) && p.getBoundingClientRect().right <= ${width} + 1) return true; return false }
  const page = Math.max(document.documentElement.scrollWidth, document.body.scrollWidth)
  if (page > ${width} + 1) {
    const wide = [...document.querySelectorAll('body *')].filter(e => e.getBoundingClientRect().right > ${width} + 1 && !scrolls(e)).at(-1)
    out.push('horizontal scrolling: the page is ' + page + ' px wide' + (wide ? ', e.g. ' + name(wide) : ''))
  }
  for (const e of document.querySelectorAll('main a[href], main button, main input, main select, main textarea, header a, header button, .narrow a[href], .narrow button, .narrow input, .narrow select, .public-help button, dialog[open] button')) {
    const r = e.getBoundingClientRect()
    if (!r.width || !r.height || e.getAttribute('aria-hidden') === 'true' || getComputedStyle(e).visibility === 'hidden' || scrolls(e)) continue
    if (r.right > ${width} + 1 || r.left < -1) out.push('out of view: ' + name(e))
  }
  return out.slice(0, 5)
})()`

const work = mkdtempSync(join(tmpdir(), 'layout-'))
const server = record ? null : await mockServer(join(frontend, 'dist'), fixtures)
const web = record ?? server.url
const browser = await Browser.launch(work)
const failures = [], started = Date.now()
let visited = 0

/** Waits until the page has loaded its data: a heading is there, nothing says "loading" and no request is under way. */
async function settled(p) {
  await p.wait(`!!document.querySelector('main h1, main h2, .narrow h1')`, 30000, 'a heading')
  // The recording waits longer for silence: a page may start a second round of calls only after the first one is answered.
  const quiet = record ? 2000 : 400, until = Date.now() + (record ? 60000 : 15000)
  let calls = -1, since = Date.now()
  for (;;) {
    await sleep(100)
    const seen = p.requests.filter(r => r.url.includes('/api/'))
    if (seen.length !== calls) { calls = seen.length; since = Date.now() }
    const busy = seen.some(r => !r.status) || Date.now() - since < quiet || (server ? server.state.active > 0 : false)
    const loading = await p.eval(`/(wird|werden) geladen|Laden …/.test(document.body.innerText)`)
    if (!busy && !loading) return
    if (Date.now() > until) return
  }
}

/** The recording takes what the dev stack answers to the GET calls of the page. */
async function keep(p) {
  for (const r of p.requests.splice(0)) {
    const url = new URL(r.url)
    if (r.method !== 'GET' || !url.pathname.startsWith('/api/') || !r.status) continue
    try {
      let body
      for (let i = 0; body === undefined; i++)
        try { ({ body } = await p.send('Network.getResponseBody', { requestId: r.id })) } catch (e) { if (i >= 20) throw e; await sleep(250) }
      const answer = { ...(r.status !== 200 && { status: r.status }), body: JSON.parse(body) }
      recorded[`GET ${url.pathname}`] ??= answer
    } catch { /* not JSON (a file) or no body */ }
  }
}

async function inspect(p, path, width, open) {
  const where = `${path} at ${width} px`
  const fail = text => failures.push(`${where}: ${text}`)
  for (const problem of await p.eval(problemsAt(width))) fail(problem)
  if (open) {
    if (!await p.eval(`__t.shown(document.querySelector('.public-help button'))`)) return fail('the help button is not there')
    await p.eval(`document.querySelector('.public-help button').click()`)
    if (!await p.eval(`__t.shown(document.querySelector('dialog[open]'))`)) fail('the help does not open')
    for (const problem of await p.eval(problemsAt(width))) fail('with the help open: ' + problem)
    await p.eval(`document.querySelector('dialog[open] > button').click()`)
    return
  }
  if (!await p.eval(`__t.shown(document.querySelector('.help-button'))`)) fail('the help button is not there')
  const burger = await p.eval(`__t.shown(document.querySelector('.burger'))`)
  if (burger) await p.eval(`document.querySelector('.burger').click()`)
  else if (width < 761) fail('there is no menu button')
  await sleep(50)
  const lost = await p.eval(`(() => {
    const nav = document.querySelector('nav'); if (!nav || !__t.shown(nav)) return ['the navigation is not shown']
    const links = [...nav.querySelectorAll('a')]; if (links.length < 5) return ['the navigation has only ' + links.length + ' links']
    return links.filter(a => { a.scrollIntoView({ block: 'nearest' }); const r = a.getBoundingClientRect(), h = document.elementFromPoint(r.x + r.width / 2, r.y + r.height / 2)
      return r.left < -1 || r.right > ${width} + 1 || !(h && (a === h || a.contains(h))) }).map(a => 'menu entry not reachable: ' + a.innerText)
  })()`)
  lost.slice(0, 5).forEach(fail)
  if (burger) await p.eval(`document.querySelector('.burger').click()`)
}

try {
  let person, todo
  if (record) person = await signIn(browser, web, arg('user') ?? 'praesident', arg('password') ?? 'dev-only')
  else {
    person = await browser.person('layout')
    const token = ['e30', Buffer.from(JSON.stringify({ realm_access: { roles: ROLES } })).toString('base64url'), 'x'].join('.')
    const user = { access_token: token, token_type: 'Bearer', scope: 'openid profile email', profile: { sub: 'layout', name: 'Paula Präsidentin' }, expires_at: 4102444800 }
    await person.send('Page.addScriptToEvaluateOnNewDocument', { source: `if (location.protocol === "http:") sessionStorage.setItem(${JSON.stringify(`oidc.user:${web}/auth:${CLIENT_ID}`)}, ${JSON.stringify(JSON.stringify(user))})` })
  }
  // The recording starts with the lists, so that the pages of one record can be addressed afterwards.
  if (record) for (const path of ['/antraege', '/inventar']) { await person.goto(web + path); await settled(person); await keep(person) }
  todo = pages(record ? recorded : fixtures)
  const seen = new Set(todo.map(t => t.path))
  for (const [width, height] of record ? [SIZES[2]] : SIZES) {
    await person.size(width, height)
    // The list grows while it runs: tab bars lead to further pages.
    for (const { path, open } of todo) {
      const errorsBefore = person.console.length
      try {
        await person.send('Page.navigate', { url: 'about:blank' })
        await person.goto(web + path)
        await settled(person)
        if (record) await keep(person)
        else await inspect(person, path, width, open)
        if (!open) {
          const sub = await person.eval(`[...document.querySelectorAll('main a[href^="${path.replace(/#.*/, '')}/"]')].map(a => a.getAttribute('href'))`)
          // Tabs only: records of a list are covered by the examples.
          for (const href of sub) if (path !== '/' && path !== '/hilfe' && /^\/[a-z/-]+$/.test(href) && !seen.has(href)) { seen.add(href); todo.push({ path: href, open }) }
        }
        if (shots) { mkdirSync(shots, { recursive: true }); await person.shot(join(shots, `${path.replace(/[#/]+/g, '_')}-${width}.png`)) }
      } catch (e) { failures.push(`${path} at ${width} px: ${e.message}`) }
      visited++
      for (const c of person.console.slice(errorsBefore)) {
        // The browser logs every refused call; the answers without test data are listed at the end.
        if (/warn/.test(c.kind) || (c.kind === 'log.network' && (record || /\/(api|club)\//.test(c.url ?? '')))) continue
        failures.push(`${path} at ${width} px: console: ${c.text}`)
      }
    }
  }
} finally {
  await browser.close()
  server?.close()
  rmSync(work, { recursive: true, force: true, maxRetries: 5, retryDelay: 200 })
}

if (record) {
  const sorted = Object.fromEntries(Object.entries(recorded).sort(([a], [b]) => a.localeCompare(b)))
  writeFileSync(recordedFile, JSON.stringify(sorted, null, 1) + '\n')
  console.log(`Recorded ${Object.keys(sorted).length} answers in ${recordedFile}. Look at them before committing: invented data only.`)
}
if (server?.missing.size) console.log(`No test data (the page showed an error there; record again to cover it):\n  ${[...server.missing].sort().join('\n  ')}`)
if (failures.length) {
  console.error(`Layout test failed (${failures.length}):\n  - ` + [...new Set(failures)].join('\n  - '))
  process.exit(1)
}
console.log(`${record ? 'Visited' : 'Layout test passed:'} ${visited} page views in ${((Date.now() - started) / 1000).toFixed(0)} s.`)
