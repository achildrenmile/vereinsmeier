// Minimal CDP driver for headless chromium (Node >= 22, no dependencies). Used by screenshots.mjs.
import { spawn } from 'node:child_process'
import { mkdirSync, rmSync, writeFileSync } from 'node:fs'
import { join } from 'node:path'

export const sleep = ms => new Promise(r => setTimeout(r, ms))

/** Runs inside the page: helpers to find things the way a person does. */
const HELPERS = `(() => {
  const norm = s => (s ?? '').replace(/\\s+/g, ' ').trim()
  const shown = e => !!e && e.getClientRects().length > 0 && getComputedStyle(e).visibility !== 'hidden'
  const root = scope => scope ? [...document.querySelectorAll(scope.css ?? '*')].filter(e => !scope.has || norm(e.innerText).includes(scope.has)).filter(shown)[scope.nth ?? 0] : document.body
  window.__t = {
    norm, shown, root,
    field(label, scope, nth = 0) {
      const r = root(scope); if (!r) return null
      const hits = [...r.querySelectorAll('label')].filter(l => shown(l) && norm(l.querySelector('span')?.innerText ?? l.innerText).startsWith(label))
      const l = hits[nth]; return l ? l.querySelector('input,select,textarea') : null
    },
    button(text, scope, nth = 0) {
      const r = root(scope); if (!r) return null
      const all = [...r.querySelectorAll('button,a,[role=button],input[type=submit]')].filter(shown)
      const t = e => norm(e.innerText || e.value)
      const hits = all.filter(e => t(e) === text); const list = hits.length ? hits : all.filter(e => t(e).startsWith(text))
      return list[nth] ?? null
    },
    set(e, v) {
      // A select is chosen by the value of the option or by the text a person reads (the beginning is enough).
      if (e instanceof HTMLSelectElement) { const o = [...e.options].find(o => o.value === v) ?? [...e.options].find(o => norm(o.text) === v) ?? [...e.options].find(o => v && norm(o.text).startsWith(v)) ?? [...e.options].find(o => v && norm(o.text).includes(v)); if (o) v = o.value }
      const p = e instanceof HTMLTextAreaElement ? HTMLTextAreaElement : e instanceof HTMLSelectElement ? HTMLSelectElement : HTMLInputElement
      Object.getOwnPropertyDescriptor(p.prototype, 'value').set.call(e, v)
      e.dispatchEvent(new Event('input', { bubbles: true })); e.dispatchEvent(new Event('change', { bubbles: true }))
    },
  }
})()`

export class Browser {
  static async launch(dir) {
    const profile = join(dir, 'profile')
    rmSync(profile, { recursive: true, force: true }); mkdirSync(profile, { recursive: true })
    const proc = spawn(process.env.CHROMIUM ?? '/usr/bin/chromium', ['--headless=new', '--remote-debugging-port=0', `--user-data-dir=${profile}`, '--no-first-run',
      '--no-default-browser-check', '--disable-gpu', '--lang=de-AT', '--disable-background-networking', '--window-size=1280,900', 'about:blank'],
      { stdio: ['ignore', 'ignore', 'pipe'], env: { ...process.env, LANGUAGE: 'de', LANG: 'de_AT.UTF-8' } })
    const b = new Browser(); b.proc = proc; b.dir = dir; b.pages = new Map(); b.pending = new Map(); b.id = 0
    const url = await new Promise((ok, no) => {
      let err = ''
      proc.stderr.on('data', d => { err += d; const m = /DevTools listening on (ws:\S+)/.exec(err); if (m) ok(m[1]) })
      proc.on('exit', c => no(new Error('chromium exited ' + c + ' ' + err.slice(-500))))
      setTimeout(() => no(new Error('chromium start timeout')), 60000)
    })
    b.ws = new WebSocket(url)
    await new Promise((ok, no) => { b.ws.onopen = ok; b.ws.onerror = no })
    b.ws.onmessage = e => b.#message(JSON.parse(e.data))
    b.popups = []
    await b.send('Target.setDiscoverTargets', { discover: true })
    return b
  }
  #message(m) {
    if (m.id) {
      const p = this.pending.get(m.id); this.pending.delete(m.id)
      if (p) m.error ? p.no(new Error(`${p.method}: ${m.error.message}`)) : p.ok(m.result)
      return
    }
    if (m.method === 'Target.targetCreated' && m.params.targetInfo.type === 'page') this.popups.push(m.params.targetInfo)
    if (m.method === 'Target.targetInfoChanged') { const t = this.popups.find(x => x.targetId === m.params.targetInfo.targetId); if (t) Object.assign(t, m.params.targetInfo) }
    if (m.sessionId) this.pages.get(m.sessionId)?.event(m.method, m.params)
  }
  send(method, params = {}, sessionId) {
    const id = ++this.id
    return new Promise((ok, no) => {
      this.pending.set(id, { ok, no, method })
      this.ws.send(JSON.stringify({ id, method, params, sessionId }))
      setTimeout(() => { if (this.pending.delete(id)) no(new Error(`${method}: no answer in 60 s`)) }, 60000)
    })
  }
  /** A page in its own cookie jar (one person). `ip` becomes CF-Connecting-IP, like behind the production tunnel. */
  async person(name, { ip, width = 1280, height = 900 } = {}) {
    const { browserContextId } = await this.send('Target.createBrowserContext')
    const downloads = join(this.dir, 'downloads', name); rmSync(downloads, { recursive: true, force: true }); mkdirSync(downloads, { recursive: true })
    await this.send('Browser.setDownloadBehavior', { behavior: 'allow', browserContextId, downloadPath: downloads, eventsEnabled: true })
    const page = await this.tab(name, browserContextId, { ip, width, height })
    page.downloads = downloads
    return page
  }
  async tab(name, browserContextId, { ip, width = 1280, height = 900 } = {}) {
    const { targetId } = await this.send('Target.createTarget', { url: 'about:blank', browserContextId })
    const { sessionId } = await this.send('Target.attachToTarget', { targetId, flatten: true })
    const p = new Page(this, sessionId, name); p.targetId = targetId; p.contextId = browserContextId; p.ip = ip
    this.pages.set(sessionId, p)
    await p.send('Page.enable'); await p.send('Runtime.enable'); await p.send('Log.enable'); await p.send('Network.enable')
    await p.send('Page.addScriptToEvaluateOnNewDocument', { source: HELPERS })
    if (ip) await p.send('Network.setExtraHTTPHeaders', { headers: { 'CF-Connecting-IP': ip } })
    await p.size(width, height)
    return p
  }
  async close() {
    const done = new Promise(r => this.proc.once('exit', r))
    this.send('Browser.close').catch(() => {})
    await Promise.race([done, sleep(5000)])
    if (this.proc.exitCode === null) this.proc.kill('SIGKILL')
  }
}

export class Page {
  constructor(b, sid, name) { this.b = b; this.sid = sid; this.name = name; this.console = []; this.requests = []; this.dialogs = [] }
  send(m, p) { return this.b.send(m, p, this.sid) }
  event(m, p) {
    const add = (kind, text, url) => this.console.push({ page: this.name, at: this.lastUrl, kind, text, url })
    if (m === 'Runtime.consoleAPICalled' && ['error', 'warning', 'assert'].includes(p.type)) add('console.' + p.type, p.args.map(a => a.value ?? a.description ?? '').join(' ').slice(0, 600))
    if (m === 'Runtime.exceptionThrown') add('exception', (p.exceptionDetails.exception?.description ?? p.exceptionDetails.text).slice(0, 600))
    // Containers started by others on this machine change the network interfaces; Chromium then aborts running loads.
    if (m === 'Log.entryAdded' && p.entry.text.includes('ERR_NETWORK_CHANGED')) { this.netChanged = true; console.log('NOTE  ERR_NETWORK_CHANGED, page is loaded again'); return }
    if (m === 'Log.entryAdded' && ['error', 'warning'].includes(p.entry.level)) add('log.' + p.entry.source, p.entry.text.slice(0, 600), p.entry.url)
    if (m === 'Page.frameNavigated' && !p.frame.parentId) this.lastUrl = p.frame.url.replace(/#.*/, '')
    if (m === 'Page.navigatedWithinDocument') this.lastUrl = p.url.replace(/#.*/, '')
    if (m === 'Network.requestWillBeSent') this.requests.push({ id: p.requestId, method: p.request.method, url: p.request.url, body: p.request.postData })
    if (m === 'Network.responseReceived') { const r = this.requests.findLast(x => x.id === p.requestId); if (r) r.status = p.response.status }
    if (m === 'Page.javascriptDialogOpening') { this.dialogs.push(p.message); this.send('Page.handleJavaScriptDialog', { accept: true }).catch(() => {}) }
  }
  async size(width, height = 900) {
    await this.send('Emulation.setDeviceMetricsOverride', { width, height, deviceScaleFactor: 1, mobile: width < 768 })
    await this.send('Emulation.setTouchEmulationEnabled', { enabled: width < 1024 })
  }
  async eval(expr) {
    const r = await this.send('Runtime.evaluate', { expression: expr, awaitPromise: true, returnByValue: true, userGesture: true })
    if (r.exceptionDetails) throw new Error('eval: ' + (r.exceptionDetails.exception?.description ?? r.exceptionDetails.text).slice(0, 400))
    return r.result.value
  }
  async goto(url) {
    // A fragment-only change does not load the page; go through about:blank like a fresh tab.
    if (url.includes('#')) { await this.send('Page.navigate', { url: 'about:blank' }); await this.wait(`location.href === 'about:blank'`) }
    const r = await this.send('Page.navigate', { url })
    if (r.errorText) throw new Error(`goto ${url}: ${r.errorText}`)
    await this.wait(`document.readyState === 'complete' && !!window.__t`, 60000, 'page load')
    await sleep(250)
    for (let i = 0; this.netChanged && i < 4; i++) { this.netChanged = false; await this.send('Page.reload'); await sleep(1000); await this.wait(`document.readyState === 'complete' && !!window.__t`, 60000, 'page reload'); await sleep(250) }
  }
  async wait(expr, ms = 45000, what = expr) {
    const until = Date.now() + ms
    let last
    for (;;) {
      try { const v = await this.eval(expr); if (v) return v } catch (e) { last = e.message }
      if (Date.now() > until) throw new Error(`timeout waiting for ${what}${last ? ` (${last})` : ''}; page says: ${(await this.text().catch(() => '')).slice(0, 400)}`)
      await sleep(150)
    }
  }
  text(scope) { return this.eval(`__t.norm(__t.root(${JSON.stringify(scope ?? null)})?.innerText)`) }
  async see(text, ms, scope) { await this.wait(`__t.norm(__t.root(${JSON.stringify(scope ?? null)})?.innerText).includes(${JSON.stringify(text)})`, ms, `"${text}"`) }
  async sees(text, scope) { return (await this.text(scope)).includes(text) }
  #q(kind, args) { return `__t.${kind}(${args.map(a => JSON.stringify(a ?? undefined) ?? 'undefined').join(',')})` }
  async clickExpr(expr, what) {
    await this.wait(`!!(${expr})`, 45000, what)
    const p = await this.eval(`(async () => { const e = ${expr}; e.scrollIntoView({ block: 'center', behavior: 'instant' }); await new Promise(r => requestAnimationFrame(() => r()));
      for (let last = '', same = 0, i = 0; same < 4 && i < 60; i++) { const b = e.getBoundingClientRect(), k = [b.x, b.y].join(); same = k === last ? same + 1 : 0; last = k; await new Promise(r => setTimeout(r, 100)) } // content that still loads moves the target
      const r = e.getClientRects()[0]; const x = r.x + r.width / 2, y = r.y + r.height / 2; const h = document.elementFromPoint(x, y);
      return { x, y, disabled: !!e.disabled || !!e.closest('fieldset:disabled'), covered: !(h && (e === h || e.contains(h) || h.contains(e) || e.closest('label')?.contains(h))) && (h?.outerHTML ?? 'nothing').slice(0, 120) } })()`)
    if (p.disabled) throw new Error(`${what} is disabled`)
    if (p.covered) throw new Error(`${what} is covered by ${p.covered}`)
    for (const type of ['mouseMoved', 'mousePressed', 'mouseReleased'])
      await this.send('Input.dispatchMouseEvent', { type, x: p.x, y: p.y, button: type === 'mouseMoved' ? 'none' : 'left', clickCount: 1 })
    await sleep(120)
  }
  click(text, scope, nth) { return this.clickExpr(this.#q('button', [text, scope, nth]), `button "${text}"`) }
  isDisabled(text, scope) { return this.eval(`${this.#q('button', [text, scope])}?.disabled`) }
  has(text, scope) { return this.eval(`!!${this.#q('button', [text, scope])}`) }
  hasField(label, scope) { return this.eval(`!!${this.#q('field', [label, scope])}`) }
  value(label, scope, nth) { return this.eval(`${this.#q('field', [label, scope, nth])}?.value`) }
  /** Text fields get real key input; date and select the native setter. */
  async fill(label, value, scope, nth) {
    const q = this.#q('field', [label, scope, nth])
    await this.wait(`!!(${q})`, 45000, `field "${label}"`)
    const type = await this.eval(`(() => { const e = ${q}; e.scrollIntoView({ block: 'center' }); return e.tagName === 'SELECT' ? 'select' : e.type })()`)
    if (type === 'select' || type === 'date') return this.eval(`__t.set(${q}, ${JSON.stringify(value)})`).then(() => sleep(60))
    await this.eval(`(() => { const e = ${q}; e.focus(); e.select?.() })()`)
    if (value === '') await this.key('Delete'); else await this.send('Input.insertText', { text: value })
    const now = await this.eval(`${q}.value`)
    if (now.replace(/\r\n/g, '\n') !== value) throw new Error(`field "${label}" holds "${now}" instead of "${value}"`)
  }
  async key(key) { for (const type of ['keyDown', 'keyUp']) await this.send('Input.dispatchKeyEvent', { type, key, code: key, windowsVirtualKeyCode: { Delete: 46, Enter: 13, Tab: 9 }[key] }) }
  check(text, scope) { return this.clickExpr(`[...(__t.root(${JSON.stringify(scope ?? null)})?.querySelectorAll('label.check') ?? [])].find(l => __t.norm(l.innerText).includes(${JSON.stringify(text)}))?.querySelector('input')`, `checkbox "${text}"`) }
  async file(selector, path, nth = 0) {
    const { root } = await this.send('DOM.getDocument', { depth: 0 })
    const { nodeIds } = await this.send('DOM.querySelectorAll', { nodeId: root.nodeId, selector })
    if (!nodeIds[nth]) throw new Error(`no file input ${selector}`)
    await this.send('DOM.setFileInputFiles', { nodeId: nodeIds[nth], files: [path] })
    await sleep(300)
  }
  /** Screenshot of the viewport as WebP (small files for the help articles). */
  async webp(path, quality = 72) {
    const { data } = await this.send('Page.captureScreenshot', { format: 'webp', quality })
    writeFileSync(path, Buffer.from(data, 'base64'))
  }
  async shot(path, full = true) {
    if (!full) { const { data } = await this.send('Page.captureScreenshot', { format: 'png' }); return writeFileSync(path, Buffer.from(data, 'base64')) }
    const { cssContentSize: s } = await this.send('Page.getLayoutMetrics')
    const { data } = await this.send('Page.captureScreenshot', { format: 'png', captureBeyondViewport: true, clip: { x: 0, y: 0, width: Math.ceil(s.width), height: Math.min(Math.ceil(s.height), 9000), scale: 1 } })
    writeFileSync(path, Buffer.from(data, 'base64'))
  }
  offline(v) { return this.send('Network.emulateNetworkConditions', { offline: v, latency: 0, downloadThroughput: -1, uploadThroughput: -1 }) }
}

/** Signs a user of the development realm in and returns the page (own cookie jar). The caller has to make sure that `web` is a test instance. */
export async function signIn(browser, web, user, password) {
  const p = await browser.person(user); await p.goto(web + '/')
  await p.click('Anmelden', { css: '.login' })
  await p.wait(`!!document.querySelector('#username')`, 60000, 'login page')
  await p.eval(`document.querySelector('#username').focus()`); await p.send('Input.insertText', { text: user })
  await p.eval(`document.querySelector('#password').focus()`); await p.send('Input.insertText', { text: password })
  await p.clickExpr(`document.querySelector('#kc-login')`, 'login button')
  await p.wait(`location.origin === ${JSON.stringify(web)} && !!document.querySelector('.shell')`, 60000, 'app after login')
  return p
}
