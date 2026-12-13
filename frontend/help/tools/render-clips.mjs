// Renders the help clips (UC-H-02, ADR 0018): drives a real browser through the steps of a script against a local test
// instance with invented data, takes a picture per moment, and encodes video (H.264 in MP4) and WebVTT subtitles.
//   node render-clips.mjs --web http://localhost:5173 --out <directory> [--only id,id] [--force] [--draft] [--list|--check]
//        [--password dev-only] [--reset "<command run before every clip, with $CLIP_SEEDS set to the seed files of the clip>"] [--stills <directory>] [--max-load 12]
// Only a clip whose hash changed (script, renderer, uploaded files, source files, seed data) is rendered; the other files are not
// touched. The browser and ffmpeg are tools of the person who renders, they are not part of the repository or the image.
import { spawnSync } from 'node:child_process'
import { copyFileSync, existsSync, mkdirSync, readFileSync, readdirSync, renameSync, rmSync, writeFileSync } from 'node:fs'
import { loadavg } from 'node:os'
import { join, resolve } from 'node:path'
import { Browser, signIn, sleep } from './cdp.mjs'
import { clipHash, frontendDir, loadScripts, readInputs, seedPaths, stateOf } from './clips.mjs'
import { durationOf, lengthProblems, stepMillis, toVtt, RENDERER_VERSION } from '../../src/help/clip.ts'

const argv = process.argv.slice(2)
const flag = n => argv.includes('--' + n)
const arg = (n, d) => { const i = argv.indexOf('--' + n); return i >= 0 ? argv[i + 1] : d }
const web = arg('web', 'http://localhost:5173'), password = arg('password', 'dev-only')
const out = resolve(arg('out', join(frontendDir, 'help', 'videos', '.out')))
const only = (arg('only', '') ?? '').split(',').filter(Boolean)
const maxLoad = Number(arg('max-load', '12'))
const work = join(frontendDir, 'help', 'tools', '.work', 'clips')
const stills = arg('stills')
const fail = m => { console.error('ERROR ' + m); process.exit(1) }

// Safety: only a test instance on this machine, never a real club.
const host = new URL(web).hostname
if (!['localhost', '127.0.0.1', '[::1]'].includes(host)) fail(`--web ${web}: clips are only recorded on an instance on this machine (localhost) with invented data.`)

const scripts = loadScripts()
const bad = scripts.filter(s => s.problems.length)
if (bad.length) fail(bad.map(b => `${b.file}:\n  - ${b.problems.join('\n  - ')}`).join('\n'))
const unknown = only.filter(id => !scripts.some(s => s.script.id === id))
if (unknown.length) fail(`unknown clip: ${unknown.join(', ')}`)

const plan = scripts.map(({ script }) => {
  const hash = clipHash(script, readInputs(script))
  let meta = null
  try { meta = JSON.parse(readFileSync(join(out, `${script.id}.json`), 'utf8')) } catch { /* not rendered */ }
  const files = existsSync(join(out, `${script.id}.mp4`)) && existsSync(join(out, `${script.id}.vtt`))
  const state = script.status === 'draft' ? 'draft' : stateOf(meta, hash, files)
  return { script, hash, state }
})
for (const p of plan) console.log(`${p.state.padEnd(10)} ${p.script.id}  (${(durationOf(p.script) / 1000).toFixed(0)} s, ${p.script.steps.length} steps)`)
const known = new Set(scripts.map(s => s.script.id))
for (const f of existsSync(out) ? readdirSync(out).filter(f => f.endsWith('.json')) : []) if (!known.has(f.slice(0, -5))) console.log(`orphan     ${f.slice(0, -5)}  (no script; delete the files by hand)`)
if (flag('list')) process.exit(0)
if (flag('check')) process.exit(plan.some(p => p.state === 'stale' || p.state === 'missing') ? 1 : 0)

const todo = plan.filter(p => (only.length ? only.includes(p.script.id) : true) && (p.state === 'draft' ? flag('draft') : flag('force') || p.state !== 'unchanged'))
if (!todo.length) { console.log('Nothing to render, every clip matches its hash.'); process.exit(0) }
for (const p of todo) { const l = lengthProblems(p.script); if (l.length && p.state !== 'draft') fail(`${p.script.id}: ${l.join(' ')}`) }

for (const tool of ['ffmpeg']) if (spawnSync(tool, ['-version']).status !== 0) fail(`${tool} is needed to render (not part of the repository or the image).`)
mkdirSync(out, { recursive: true })

/** Rendering is slow and the machine may be shared: wait until the load is low. */
async function waitForLoad() {
  for (let i = 0; loadavg()[0] > maxLoad; i++) {
    if (i === 0) console.log(`load ${loadavg()[0].toFixed(1)} is above ${maxLoad}, waiting …`)
    if (i > 120) fail('the load stayed high for an hour')
    await sleep(30000)
  }
}

// --- What a viewer sees: a dot that points, a frame around the thing a step is about ---
const OVERLAY = `(() => {
  if (window.__vm) return
  const mk = (id, css) => { const e = document.createElement('div'); e.id = id; e.setAttribute('aria-hidden', 'true'); e.style.cssText = 'position:fixed;pointer-events:none;z-index:2147483647;display:none;' + css; document.body.appendChild(e); return e }
  const dot = mk('__vm_dot', 'width:22px;height:22px;margin:-11px 0 0 -11px;border-radius:50%;background:rgba(232,89,12,.85);border:3px solid #fff;box-shadow:0 1px 6px rgba(0,0,0,.5)')
  const ring = mk('__vm_ring', 'border:3px solid #e8590c;border-radius:6px;box-shadow:0 0 0 4px rgba(232,89,12,.25)')
  const norm = s => (s ?? '').replace(/\\u00ad/g, '').replace(/\\s+/g, ' ').trim() // soft hyphens are invisible
  const shown = e => !!e && e.getClientRects().length > 0 && getComputedStyle(e).visibility !== 'hidden'
  const label = e => {
    const l = e.closest('label'); const own = l && !l.matches('.check') ? l.querySelector('span') : null
    return norm(e.getAttribute('aria-label') ?? own?.innerText ?? (l?.matches('.check') ? l.innerText : null) ?? (e.id && document.querySelector('label[for="' + e.id + '"]')?.innerText) ?? e.placeholder ?? '')
  }
  const textOf = e => norm(e.getAttribute('aria-label') || e.innerText || e.value || e.title || e.alt)
  const SELECT = { button: 'button,[role=button],input[type=submit],input[type=button]', link: 'a[href],[role=link]',
    textbox: 'input:not([type=checkbox]):not([type=radio]):not([type=file]):not([type=submit]):not([type=button]):not([type=hidden]),textarea', combobox: 'select',
    checkbox: 'input[type=checkbox]', radio: 'input[type=radio]', heading: 'h1,h2,h3,h4,[role=heading]', file: 'input[type=file]', text: 'a,button,td,th,li,p,span,div,label,strong,em,h1,h2,h3,h4' }
  window.__vm = {
    // The element a person would point at: by role and visible name (exact, else the name at its start). "text" is the smallest element holding the text.
    find(role, name, nth = 0) {
      let all = [...document.querySelectorAll(SELECT[role])]
      if (role !== 'file') all = all.filter(shown)
      if (role === 'file') return all[nth] ?? null
      const nameOf = e => (role === 'textbox' || role === 'combobox' || role === 'checkbox' || role === 'radio') ? (label(e) || textOf(e)) : textOf(e)
      let hits = all.filter(e => nameOf(e) === name)
      if (!hits.length) hits = all.filter(e => nameOf(e).startsWith(name))
      if (role === 'text') hits = hits.filter(e => ![...e.children].some(c => shown(c) && textOf(c).includes(name)))
      return hits[nth] ?? null
    },
    hidePointer() { dot.style.display = 'none' },
    point(x, y, pressed) { dot.style.display = 'block'; dot.style.left = x + 'px'; dot.style.top = y + 'px'; dot.style.transform = pressed ? 'scale(.7)' : ''; dot.style.outline = pressed ? '8px solid rgba(232,89,12,.3)' : '' },
    frame(r) { if (!r) { ring.style.display = 'none'; return }; ring.style.display = 'block'; Object.assign(ring.style, { left: r.x - 5 + 'px', top: r.y - 4 + 'px', width: r.width + 10 + 'px', height: r.height + 8 + 'px' }) },
    reveal(e) { e.scrollIntoView({ block: 'center', behavior: 'instant' }); const r = e.getBoundingClientRect(); return { x: r.x, y: r.y, width: r.width, height: r.height } },
  }
})()`

async function renderClip({ script, hash }, browser, sessions) {
  const dir = join(work, script.id)
  rmSync(dir, { recursive: true, force: true }); mkdirSync(dir, { recursive: true })
  if (arg('reset')) { const seeds = seedPaths(script).map(f => join(frontendDir, f)).join(' ') // for the command: the data this clip needs, on top of the members
    const r = spawnSync('sh', ['-c', arg('reset')], { stdio: 'inherit', cwd: frontendDir, env: { ...process.env, CLIP_SEEDS: seeds } }); if (r.status !== 0) fail('--reset failed') }
  if (!sessions.has(script.login)) sessions.set(script.login, await signIn(browser, web, script.login, password))
  // Things that have to be there before the clip starts and are not part of it (a request made by another login, for example).
  for (const prep of script.prepare ?? []) {
    if (!sessions.has(prep.login)) sessions.set(prep.login, await signIn(browser, web, prep.login, password))
    const q = sessions.get(prep.login)
    for (const st of prep.steps) {
      if (st.do === 'goto') await q.goto(web + st.path)
      else if (st.do === 'click') await q.click(st.name)
      else if (st.do === 'fill') {
        // a field with a visible label, or one with an aria-label only
        const aria = `document.querySelector('[aria-label=${JSON.stringify(st.label)}]')`
        await q.wait(`!!(${aria} || document.querySelector('label'))`, 45000, `field "${st.label}"`); await sleep(300)
        if (await q.eval(`!!${aria}`)) await q.eval(`__t.set(${aria}, ${JSON.stringify(st.value)})`); else await q.fill(st.label, st.value)
      }
      else if (st.do === 'see') await q.see(st.text, 30000)
      await sleep(400)
    }
  }
  const p = sessions.get(script.login)
  const { width, height } = script.viewport ?? { width: 1280, height: 720 }
  await p.size(width, height)
  await p.goto(web + script.start)
  await p.wait(`document.querySelector('main, .shell') && !document.body.innerText.includes('Laden')`, 30000, 'start page').catch(() => {})
  await p.eval(OVERLAY)
  const frames = []
  // The part of the page that is shown, in CSS pixels of the window. A phone shows the video about 316 px wide, so the picture
  // zooms (smoothly, in a few pictures) to what the step is about: the field with its label, the button.
  const full = { x: 0, y: 0, w: width }
  let view = full
  const zoomW = Math.min(width, script.zoom ?? 480)
  const viewFor = r => {
    const w = zoomW, h = w * height / width
    const wide = r.width > w - 60
    const x = Math.max(0, Math.min(width - w, wide ? r.x - 30 : r.x + r.width / 2 - w / 2))
    const y = Math.max(0, Math.min(height - h, r.height > h - 90 ? r.y - 50 : r.y + r.height / 2 - h * 0.55))
    return { x, y, w }
  }
  const mix = (a, b, t) => ({ x: a.x + (b.x - a.x) * t, y: a.y + (b.y - a.y) * t, w: a.w + (b.w - a.w) * t })
  const snap = async (ms, v = view) => {
    const [sx, sy] = await p.eval(`[scrollX, scrollY]`)
    const { data } = await p.send('Page.captureScreenshot', { format: 'png', clip: { x: v.x + sx, y: v.y + sy, width: v.w, height: v.w * height / width, scale: width / v.w } })
    const file = join(dir, `f${String(frames.length).padStart(4, '0')}.png`)
    writeFileSync(file, Buffer.from(data, 'base64')); frames.push({ file, ms })
  }
  let pointer = { x: width * 0.8, y: height * 0.4 }
  const finder = s => `__vm.find(${JSON.stringify(s.role)}, ${JSON.stringify(s.name ?? '')}, ${s.nth ?? 0})`

  try {
  for (const [i, step] of script.steps.entries()) {
    const total = stepMillis(step); let used = 0
    const take = async (ms, v) => { await snap(ms, v); used += ms }
    // Moves the shown part to `to` in a few pictures (ease in and out), 150 ms each.
    const glide = async to => {
      if (to.x === view.x && to.y === view.y && to.w === view.w) return
      for (const t of [0.2, 0.55, 0.85, 1]) { const e = t * t * (3 - 2 * t); await take(150, mix(view, to, e)) }
      view = to
    }
    const point = async (expr, what, press) => {
      await p.wait(`!!(${expr})`, 45000, what)
      const r = await p.eval(`__vm.reveal(${expr})`); await sleep(250)
      // The pointer rests at (or just behind) the right end of the element, so that it does not cover the words in it.
      const target = { x: r.width < 300 ? r.x + r.width + 14 : r.x + Math.min(r.width - 12, 400), y: r.y + Math.min(r.height * 0.75, 40) }
      await p.eval(`__vm.frame(${JSON.stringify(r)})`)
      const to = viewFor(r), from = view
      for (const t of [0.25, 0.5, 0.75, 1]) {
        await p.eval(`__vm.point(${pointer.x + (target.x - pointer.x) * t}, ${pointer.y + (target.y - pointer.y) * t})`)
        const e = t * t * (3 - 2 * t)
        // Pointing at something without a click: the frame marks it, a pointer on top would cover the words.
        if (!press && t === 1) await p.eval(`__vm.hidePointer()`)
        await take(t === 1 && !press ? 500 : 150, mix(from, to, e)); view = mix(from, to, e)
      }
      pointer = target
      if (press) { await p.eval(`__vm.point(${target.x}, ${target.y}, true)`); await take(250) }
    }
    switch (step.do) {
      case undefined: await glide(full); break
      case 'goto': await p.goto(web + step.path); await p.eval(OVERLAY); view = full; break
      case 'show': await point(finder(step), `${step.role} "${step.name}"`, false); break
      case 'click': await point(finder(step), `${step.role} "${step.name}"`, true); await p.eval(`__vm.frame(null)`); await p.clickExpr(finder(step), `${step.role} "${step.name}"`); await sleep(500); await glide(full); break // after a click the whole page shows what happened
      case 'fill': case 'select': {
        const field = `__vm.find(${JSON.stringify(step.do === 'select' ? 'combobox' : 'textbox')}, ${JSON.stringify(step.label)}, ${step.nth ?? 0})`
        await point(field, `field "${step.label}"`, false)
        const type = async value => {
          if (step.do === 'select' || ['date', 'datetime-local', 'time'].includes(await p.eval(`${field}.type`))) return p.eval(`__t.set(${field}, ${JSON.stringify(value)})`)
          await p.eval(`(() => { const e = ${field}; e.focus(); e.select?.() })()`)
          if (value === '') await p.key('Delete'); else await p.send('Input.insertText', { text: value })
        }
        if (step.do === 'fill' && step.value.length > 6) { await type(step.value.slice(0, Math.ceil(step.value.length / 2))); await take(350) }
        await type(step.value)
        const now = await p.eval(`${field}.value`)
        if (now.replace(/\r\n/g, '\n') !== step.value && step.do === 'fill') throw new Error(`field "${step.label}" holds "${now}" instead of "${step.value}"`)
        break
      }
      case 'check': await point(`[...document.querySelectorAll('label.check')].find(l => __t.norm(l.innerText).includes(${JSON.stringify(step.label)}))?.querySelector('input')`, `checkbox "${step.label}"`, true); await p.eval(`__vm.frame(null)`); await p.check(step.label); break
      case 'upload': await p.file('input[type=file]', join(frontendDir, 'help', 'videos', 'assets', step.file), step.nth ?? 0); break
    }
    if (step.see) await p.see(step.see, 30000)
    await sleep(500); if (step.do !== 'show') await p.eval(`__vm.frame(null)`) // a pointed-at thing stays framed while the subtitle is read
    const rest = total - used
    if (rest < 500) throw new Error(`step ${i + 1} of ${script.id}: the movements take ${used} ms, longer than the subtitle (${total} ms); add "hold"`)
    await snap(rest, view); used = total
    if (stills) { mkdirSync(stills, { recursive: true }); copyFileSync(frames.at(-1).file, join(stills, `${script.id}-${String(i + 1).padStart(2, '0')}.png`)) }
    console.log(`  step ${i + 1}/${script.steps.length}: ${step.say.slice(0, 60)}`)
  }
  } catch (e) {
    // What the page showed when a step failed, for the person who writes the script.
    if (stills) { try { mkdirSync(stills, { recursive: true }); const { data } = await p.send('Page.captureScreenshot', { format: 'png' }); writeFileSync(join(stills, `${script.id}-FAILED.png`), Buffer.from(data, 'base64')) } catch {} }
    throw e
  }

  // Encode. The concat list repeats the last file, which ffmpeg needs to honour its duration.
  const list = frames.map(f => `file '${f.file}'\nduration ${(f.ms / 1000).toFixed(3)}`).join('\n') + `\nfile '${frames.at(-1).file}'\n`
  writeFileSync(join(dir, 'list.txt'), list)
  const mp4 = join(dir, `${script.id}.mp4`)
  const r = spawnSync('nice', ['-n', '19', 'ffmpeg', '-y', '-hide_banner', '-loglevel', 'error', '-f', 'concat', '-safe', '0', '-i', join(dir, 'list.txt'), '-t', (durationOf(script) / 1000).toFixed(3), // the repeated last file would otherwise last as long as the one before
    '-vf', `fps=10,scale=${width}:${height},format=yuv420p`, '-c:v', 'libx264', '-preset', 'slow', '-crf', '30', '-tune', 'stillimage', '-profile:v', 'high', '-g', '50',
    '-threads', '1', '-an', '-movflags', '+faststart', '-map_metadata', '-1', '-fflags', '+bitexact', '-flags:v', '+bitexact', mp4], { stdio: 'inherit' })
  if (r.status !== 0) throw new Error('ffmpeg failed')
  const meta = { article: script.article, duration: durationOf(script) / 1000, hash, height, id: script.id, order: script.order ?? 0, playlist: script.playlist ?? null, renderer: RENDERER_VERSION, title: script.title, width }
  // The three files replace the old ones one by one, the description last: the app lists a clip by its description.
  writeFileSync(join(dir, `${script.id}.vtt`), toVtt(script))
  writeFileSync(join(dir, `${script.id}.json`), JSON.stringify(meta, null, 2) + '\n')
  for (const ext of ['mp4', 'vtt', 'json']) { copyFileSync(join(dir, `${script.id}.${ext}`), join(out, `.${script.id}.${ext}.tmp`)); renameSync(join(out, `.${script.id}.${ext}.tmp`), join(out, `${script.id}.${ext}`)) }
  rmSync(dir, { recursive: true, force: true })
  console.log(`rendered   ${script.id}: ${(readFileSync(join(out, `${script.id}.mp4`)).length / 1024).toFixed(0)} kB, ${meta.duration.toFixed(1)} s`)
}

await waitForLoad()
mkdirSync(work, { recursive: true })
const browser = await Browser.launch(work)
const sessions = new Map()
try {
  const failed = []
  for (const item of todo) {
    await waitForLoad(); console.log(`rendering  ${item.script.id}`)
    // A clip that cannot be rendered does not stop the others; the message says which step and what the page showed.
    try { await renderClip(item, browser, sessions) } catch (e) { failed.push(item.script.id); console.error(`FAILED     ${item.script.id}: ${e.message.slice(0, 500)}`) }
  }
  if (failed.length) { console.error(`${failed.length} clip(s) failed: ${failed.join(', ')}`); process.exitCode = 1 }
} finally { await browser.close(); rmSync(work, { recursive: true, force: true }) }
