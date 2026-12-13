// Renews the screenshots of the help articles (frontend/help/img/*.webp): headless Chromium logs in to a running test
// instance and saves each page as a small WebP. The instance must hold invented data only (seed.sql in this folder, a
// fresh test database); never point this at a real club.
//   node screenshots.mjs --web http://localhost:5173 [--only mitglieder,hilfe] [--password dev-only]
// The dev realm of deploy/dev has the users praesident and kassier (password "dev-only"). Add a picture: add a line to SHOTS,
// run the script, reference `img/<file>` in the article with an alt text.
import { mkdirSync } from 'node:fs'
import { dirname, join } from 'node:path'
import { fileURLToPath } from 'node:url'
import { Browser, signIn, sleep } from './cdp.mjs'

const arg = (name, fallback) => { const i = process.argv.indexOf('--' + name); return i > 0 ? process.argv[i + 1] : fallback }
const web = arg('web', 'http://localhost:5173'), password = arg('password', 'dev-only'), only = arg('only', '')?.split(',').filter(Boolean)
const out = join(dirname(fileURLToPath(import.meta.url)), '..', 'img'), work = join(dirname(fileURLToPath(import.meta.url)), '.work')
mkdirSync(out, { recursive: true })

/** file name (without .webp), who looks, path, a text that must be visible, window size */
const SHOTS = [
  { file: 'uebersicht', user: 'praesident', path: '/', see: 'Übersicht', width: 1000, height: 640 },
  { file: 'mitglieder', user: 'praesident', path: '/mitglieder', see: 'Anna Beispiel', width: 1000, height: 640 },
  { file: 'hilfe-liste', user: 'praesident', path: '/hilfe', see: 'Erste Schritte', width: 1000, height: 640 },
  { file: 'hilfe-suche', user: 'praesident', path: '/hilfe', see: 'Erste Schritte', width: 1000, height: 560, search: 'beitrag' },
]

const browser = await Browser.launch(work)
const sessions = new Map()
async function signedIn(user) {
  if (!sessions.has(user)) sessions.set(user, await signIn(browser, web, user, password))
  return sessions.get(user)
}
try {
  for (const s of SHOTS.filter(s => !only?.length || only.includes(s.file))) {
    const p = await signedIn(s.user)
    await p.size(s.width, s.height); await p.goto(web + s.path); await p.see(s.see)
    if (s.search) { await p.fill('Suchen', s.search); await sleep(300) }
    await p.eval(`window.scrollTo(0, 0)`); await sleep(300)
    await p.webp(join(out, s.file + '.webp'))
    console.log('saved', s.file)
  }
} finally { await browser.close() }
