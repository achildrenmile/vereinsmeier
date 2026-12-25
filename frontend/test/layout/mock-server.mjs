// Serves the built web app with a runtime config and recorded API answers: the layout test needs no API, database or login.
import { createServer } from 'node:http'
import { existsSync, readFileSync, statSync } from 'node:fs'
import { extname, join, resolve, sep } from 'node:path'

const TYPES = { '.html': 'text/html', '.js': 'text/javascript', '.css': 'text/css', '.json': 'application/json', '.svg': 'image/svg+xml', '.webp': 'image/webp', '.png': 'image/png', '.ico': 'image/x-icon' }
export const CLIENT_ID = 'vereinsmeier-web'
export const CLUB = 'Musterverein für Amateurfunk und Elektronik'

/** `fixtures`: "GET /api/x" → { status?, body }. Calls without an answer get 404 and are collected in `missing`. */
export async function mockServer(dist, fixtures) {
  const root = resolve(dist), missing = new Set()
  if (!existsSync(join(root, 'index.html'))) throw new Error(`${root}/index.html is missing; run "npm run build" first.`)
  const state = { active: 0, last: Date.now() }
  const server = createServer((req, res) => {
    state.active++
    res.on('close', () => { state.active--; state.last = Date.now() })
    const { pathname } = new URL(req.url, 'http://localhost')
    const send = (status, type, body) => { res.writeHead(status, { 'content-type': type }); res.end(body) }
    const json = (status, body) => send(status, 'application/json', JSON.stringify(body))
    if (pathname === '/config.json')
      return json(200, { clubName: CLUB, authority: `http://${req.headers.host}/auth`, clientId: CLIENT_ID, imprintUrl: 'https://example.org/impressum', privacyUrl: 'https://example.org/datenschutz' })
    if (pathname.startsWith('/api/')) {
      const key = `${req.method} ${pathname}`, hit = fixtures[key]
      if (!hit) { missing.add(key); return json(404, { error: 'Keine Testdaten für diese Anfrage.' }) }
      return json(hit.status ?? 200, hit.body)
    }
    // No club directory here: the app falls back to /config.json and has no mounted help.
    if (pathname.startsWith('/club/')) return send(404, 'text/plain', '')
    let file = join(root, decodeURIComponent(pathname))
    if (!(file + sep).startsWith(root + sep) || !existsSync(file) || !statSync(file).isFile()) file = join(root, 'index.html')
    send(200, TYPES[extname(file)] ?? 'application/octet-stream', readFileSync(file))
  })
  await new Promise(ok => server.listen(0, '127.0.0.1', ok))
  return { url: `http://127.0.0.1:${server.address().port}`, missing, state, close: () => { server.closeAllConnections(); server.close() } }
}
