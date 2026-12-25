// Renews the screenshots of the help articles (frontend/help/img/<article>.webp): headless Chromium logs in to a local dev
// stack, fills it with invented data and saves each page as a small WebP. Never point this at a real club.
//   node screenshots.mjs --web http://localhost:5173 --seed <postgres container> [--only mitglieder,hilfe] [--password dev-only]
// --seed EMPTIES that database and fills it with reset.sql, seed.sql, demo.sql and a few calls to the API; without it the
// pictures are taken of what is there. The dev realm of deploy/dev has the users praesident, kassier and pruefer.
// Add a picture: add a line to SHOTS, run the script with --only, look at the file, reference `img/<file>` in the article.
import { execFileSync } from 'node:child_process'
import { mkdirSync, readFileSync, rmSync, statSync } from 'node:fs'
import { dirname, join } from 'node:path'
import { fileURLToPath } from 'node:url'
import { Browser, signIn, sleep } from './cdp.mjs'

const arg = (name, fallback) => { const i = process.argv.indexOf('--' + name); return i > 0 ? process.argv[i + 1] : fallback }
const web = arg('web', 'http://localhost:5173'), password = arg('password', 'dev-only'), only = arg('only', '')?.split(',').filter(Boolean)
const seed = arg('seed')
const here = dirname(fileURLToPath(import.meta.url)), out = join(here, '..', 'img'), work = join(here, '.work')
if (!['localhost', '127.0.0.1', '[::1]'].includes(new URL(web).hostname)) throw new Error('Screenshots are only taken of an instance on this machine with invented data.')
mkdirSync(out, { recursive: true })

/** file name (without .webp, usually the article), path, a text that must be visible; optional: who looks, window height, search word. */
const SHOTS = [
  { file: 'uebersicht', path: '/', see: 'Übersicht' },
  { file: 'mitglieder', path: '/mitglieder', see: 'Anna Beispiel' },
  { file: 'hilfe-liste', path: '/hilfe', see: 'Erste Schritte' },
  { file: 'hilfe-suche', path: '/hilfe', see: 'Erste Schritte', height: 560, search: 'beitrag' },
  { file: 'antraege', path: '/antraege', see: 'Dora' },
  { file: 'aufgaben', path: '/aufgaben', see: 'Generalversammlung' },
  { file: 'beitraege', path: '/beitraege', see: 'Anna Beispiel' },
  { file: 'belege', path: '/belege', see: 'Beleg erfassen' },
  { file: 'beschluesse', path: '/beschluesse', see: 'Beamer' },
  { file: 'datenschutz', path: '/datenschutz/verzeichnis', see: 'Verzeichnis' },
  { file: 'einstellungen', path: '/einstellungen', see: 'Einstellungen' },
  { file: 'funktionen', path: '/funktionen', see: 'Paula' },
  { file: 'inventar', path: '/inventar', see: 'Beamer' },
  { file: 'jahrespruefung-datenschutz', path: '/datenschutz/pruefung', see: 'Jahresprüfung' },
  { file: 'kassa', path: '/kassa', see: 'Handkassa' },
  { file: 'mein-bereich', path: '/mein-bereich', see: 'Paula' },
  { file: 'onboarding', path: '/onboarding', see: 'Clara' },
  { file: 'papierarchiv', path: '/papierarchiv', see: 'Ordner Protokolle' },
  { file: 'pruefung', path: '/pruefung', see: 'Schrauben', user: 'pruefer' },
  { file: 'rechnungspruefer', path: '/rechnungspruefer', see: 'Rita' },
  { file: 'rundschreiben', path: '/rundschreiben', see: 'Vereinsabend' },
  { file: 'sitzungen', path: '/sitzungen', see: 'Neue Sitzung' },
  { file: 'uebergabe', path: '/uebergabe/zugaenge', see: 'Domain des Vereins' },
  { file: 'uebernahme', path: '/uebernahme', see: 'Alte Mitgliederliste' },
  { file: 'videos', path: '/videos', see: 'Videos' },
  { file: 'zugaenge', path: '/zugaenge', see: 'kassier@example.org' },
]

const browser = await Browser.launch(work)
const sessions = new Map()
async function signedIn(user) {
  if (!sessions.has(user)) sessions.set(user, await signIn(browser, web, user, password))
  return sessions.get(user)
}

/** A call to the API as the person signed in on this page. */
const call = (p, method, url, body) => p.eval(`(async () => {
  const key = Object.keys(sessionStorage).find(k => k.startsWith('oidc.user:'))
  const headers = { Authorization: 'Bearer ' + JSON.parse(sessionStorage.getItem(key)).access_token }
  let body = ${JSON.stringify(body ?? null)}
  if (body?.csv) { const form = new FormData(); form.append('file', new Blob([body.csv], { type: 'text/csv' }), body.name); body = form }
  else if (body) { headers['Content-Type'] = 'application/json'; body = JSON.stringify(body) }
  const r = await fetch(${JSON.stringify(url)}, { method: ${JSON.stringify(method)}, headers, body })
  const text = await r.text()
  if (!r.ok) throw new Error(${JSON.stringify(`${method} ${url}: `)} + r.status + ' ' + text.slice(0, 300))
  return text ? JSON.parse(text) : null
})()`)

async function fill() {
  const sql = [join(here, '..', 'videos', 'reset.sql'), join(here, 'seed.sql'), join(here, 'demo.sql')].map(f => readFileSync(f, 'utf8')).join('\n')
  execFileSync('docker', ['exec', '-i', seed, 'psql', '-U', 'vereinsmeier', '-d', 'vereinsmeier', '-q', '-v', 'ON_ERROR_STOP=1'], { input: sql, stdio: ['pipe', 'ignore', 'inherit'] })
  const praesident = await signedIn('praesident'), kassier = await signedIn('kassier')
  // Two logins ask for their member record; one is confirmed, the other one stays open for the page Zugänge.
  await call(praesident, 'POST', '/api/me/link-request', {})
  const [own] = await call(praesident, 'GET', '/api/account-links/pending')
  const paula = (await call(praesident, 'GET', '/api/members')).find(m => m.firstName === 'Paula')
  await call(praesident, 'POST', `/api/account-links/${own.id}/confirm`, { memberId: paula.id })
  await call(kassier, 'POST', '/api/me/link-request', {})
  await call(praesident, 'POST', '/api/circular-mails', { kind: 'Information', audience: 'AllActive', subject: 'Einladung zum Vereinsabend', body: 'Liebe Mitglieder, am ersten Freitag im Monat treffen wir uns im Vereinsheim.' })
  await call(praesident, 'POST', '/api/privacy/record/templates', {})
  const { id } = await call(praesident, 'POST', '/api/takeover/sources', { kind: 'MemberList', name: 'Alte Mitgliederliste' })
  await call(praesident, 'POST', `/api/takeover/sources/${id}/import`, { name: 'liste.csv', csv: 'Vorname;Nachname;E-Mail;Ort\nFrieda;Fiktiv;frieda@example.org;Musterstadt\nGustav;Gedacht;gustav@example.org;Musterstadt\n' })
}

try {
  if (seed) await fill()
  const failed = []
  for (const s of SHOTS.filter(s => !only?.length || only.includes(s.file))) {
    try {
      const p = await signedIn(s.user ?? 'praesident'), file = join(out, s.file + '.webp')
      await p.size(1000, s.height ?? 640); await p.goto(web + s.path); await p.see(s.see, 15000)
      if (s.search) await p.fill('Suchen', s.search)
      // Lists and pictures that load after the heading.
      await sleep(1200)
      await p.eval(`window.scrollTo(0, 0)`); await sleep(200)
      for (const quality of [72, 55, 40]) { await p.webp(file, quality); if (statSync(file).size <= 100_000) break }
      console.log('saved', s.file, Math.round(statSync(file).size / 1000), 'kB')
    } catch (e) { failed.push(s.file); console.error(`${s.file}: ${e.message}`) }
  }
  if (failed.length) { process.exitCode = 1; console.error('not saved: ' + failed.join(',')) }
} finally { await browser.close(); rmSync(work, { recursive: true, force: true, maxRetries: 5, retryDelay: 200 }) }
