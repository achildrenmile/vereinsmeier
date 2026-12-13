// Browser check of the help clips in the app (UC-H-02), against a local test instance (the API with or without Help__VideosPath):
//   node check-player.mjs --web http://localhost:5173 --expect clips|none [--user kassier] [--article belege] [--shots <directory>]
// none:  the app works without any clip: no menu entry, no player, a sentence on /videos, the article is readable.
// clips: a clip plays with subtitles, without autoplay, by keyboard, at 360 px wide, with its text below; the playlist is in order.
import { mkdirSync } from 'node:fs'
import { join } from 'node:path'
import { Browser, signIn, sleep } from './cdp.mjs'

const argv = process.argv.slice(2)
const arg = (n, d) => { const i = argv.indexOf('--' + n); return i >= 0 ? argv[i + 1] : d }
const web = arg('web', 'http://localhost:5173'), expect = arg('expect'), user = arg('user', 'kassier'), article = arg('article', 'belege'), shots = arg('shots')
if (!['clips', 'none'].includes(expect)) { console.error('--expect clips|none'); process.exit(2) }
if (!['localhost', '127.0.0.1'].includes(new URL(web).hostname)) { console.error('only a local test instance'); process.exit(2) }
let bad = 0
const ok = (cond, what) => { console.log(`${cond ? 'PASS' : 'FAIL'}  ${what}`); if (!cond) bad = 1 }

const work = join(process.env.TMPDIR ?? '/tmp', `vm-player-${process.pid}`)
const browser = await Browser.launch(work)
try {
  const p = await signIn(browser, web, user, arg('password', 'dev-only'))
  await p.size(1280, 800)
  const nav = () => p.eval(`[...document.querySelectorAll('nav a')].map(a => a.innerText.trim())`)
  const count = sel => p.eval(`document.querySelectorAll(${JSON.stringify(sel)}).length`)
  const shot = async name => { if (shots) { mkdirSync(shots, { recursive: true }); await p.shot(join(shots, name + '.png'), false) } }
  await sleep(1500)

  if (expect === 'none') {
    ok(!(await nav()).includes('Videos'), 'no menu entry "Videos" without clips')
    await p.goto(`${web}/hilfe/${article}`); await sleep(1500)
    ok(await count('video') === 0, 'no video element in the article')
    ok(await count('.clip') === 0 && !(await p.sees('wird geladen')), 'no empty player frame or loading text in the article')
    ok((await p.text()).length > 200, 'the article itself is shown')
    await p.goto(`${web}/videos`); await p.see('Videos', 10000); await sleep(1000)
    ok(await p.sees('noch keine Videos eingerichtet'), '/videos says that no videos are set up')
    ok(await count('video') === 0, 'no video element on /videos')
    await shot('none-videos')
  } else {
    ok((await nav()).includes('Videos'), 'menu entry "Videos" with clips')
    await p.goto(`${web}/hilfe/${article}`); await p.wait(`!!document.querySelector('video')`, 20000, 'the video element')
    const codec = await p.eval(`document.createElement('video').canPlayType('video/mp4; codecs="avc1.640028"')`)
    ok(codec !== '', `this browser can play H.264 in MP4 (canPlayType: "${codec}")`)
    await p.wait(`document.querySelector('video').readyState >= 1`, 20000, 'video metadata')
    const v = await p.eval(`(() => { const v = document.querySelector('video'); return { w: v.videoWidth, h: v.videoHeight, duration: v.duration, paused: v.paused, autoplay: v.autoplay, controls: v.controls,
      tracks: [...v.textTracks].map(t => ({ kind: t.kind, lang: t.language, mode: t.mode })), label: v.getAttribute('aria-label'), src: v.currentSrc.slice(0, 5) } })()`)
    ok(v.w === 1280 && v.h === 720 && v.duration > 20, `the clip loads (${v.w}x${v.h}, ${v.duration.toFixed(0)} s)`)
    ok(v.controls && !v.autoplay && v.paused, 'native controls, no autoplay, paused at the start')
    ok(v.tracks.length === 1 && v.tracks[0].kind === 'subtitles' && v.tracks[0].lang === 'de' && v.tracks[0].mode === 'showing', `German subtitles are switched on (${JSON.stringify(v.tracks)})`)
    ok(v.src === 'blob:' && v.label, 'played from memory (blob), named for screen readers')
    await p.wait(`document.querySelector('video').textTracks[0].cues?.length > 0`, 10000, 'cues')
    const cues = await p.eval(`(() => { const c = document.querySelector('video').textTracks[0].cues; return { n: c.length, first: c[0].text } })()`)
    ok(cues.n >= 5 && cues.first.length > 10, `the subtitle track holds ${cues.n} cues, the first: "${cues.first.replace(/\n/g, ' ').slice(0, 50)}…"`)
    const items = await count('.clip-transcript li')
    ok(items === cues.n, `the transcript below the video has the same ${items} lines`)
    ok(await p.eval(`document.querySelector('.clip-transcript').getBoundingClientRect().top > document.querySelector('video').getBoundingClientRect().bottom - 1`), 'the transcript is below the video')
    // By keyboard: focus the player, space plays.
    await p.eval(`document.querySelector('video').focus()`)
    for (const type of ['keyDown', 'keyUp']) await p.send('Input.dispatchKeyEvent', { type, key: ' ', code: 'Space', windowsVirtualKeyCode: 32, ...(type === 'keyDown' && { text: ' ' }) })
    await p.wait(`!document.querySelector('video').paused && document.querySelector('video').currentTime > 0.4`, 15000, 'playing after space')
    ok(true, 'space starts the video, and it advances')
    await p.eval(`document.querySelector('video').pause()`)
    // The transcript jumps.
    await p.eval(`document.querySelectorAll('.clip-transcript button')[3].click()`)
    await sleep(400)
    ok(await p.eval(`document.querySelector('video').currentTime > 10`), 'a click on a time in the transcript jumps there')
    await p.eval(`document.querySelector('video').currentTime = 3`); await p.eval(`document.querySelector('video').play()`); await sleep(1200)
    await shot('clips-article-1280')
    await p.eval(`document.querySelector('video').pause()`)
    // Range: the browser can seek in what it has; the API answers ranges (tested in the API tests).
    // Small screen.
    await p.size(360, 800); await sleep(600)
    const small = await p.eval(`(() => { const r = document.querySelector('video').getBoundingClientRect(); return { w: r.width, overflow: document.documentElement.scrollWidth > innerWidth } })()`)
    ok(small.w > 300 && small.w <= 360 && !small.overflow, `at 360 px the video is ${small.w.toFixed(0)} px wide and the page does not scroll sideways`)
    await shot('clips-article-360')
    await p.size(1280, 800)
    // The playlist page.
    await p.goto(`${web}/videos`); await p.wait(`document.querySelectorAll('.clip-list li').length > 0`, 15000, 'the list')
    const list = await p.eval(`[...document.querySelectorAll('ol.clip-list li')].map(li => li.innerText.trim().split('\\n')[0])`)
    ok(list.length >= 1 && list.every((t, i) => t.startsWith(`${i + 1}. `)), `the introduction is a numbered playlist: ${list.map(t => t.slice(0, 40)).join(' | ')}`)
    ok(await count('video') === 0, 'a clip is loaded only when it is chosen')
    await p.click(list[0].slice(0, 18)); await p.wait(`!!document.querySelector('video')`, 20000, 'the chosen clip')
    ok(await p.eval(`document.querySelector('video').paused`), 'the chosen clip does not start by itself')
    await shot('clips-videos-page')
  }
  ok(!p.console.some(c => /Content Security Policy|CSP|exception/i.test(c.text)), 'no CSP violation or exception in the console' + (p.console.length ? ` (${p.console.map(c => c.text.slice(0, 80)).join('; ')})` : ''))
} finally { await browser.close() }
process.exit(bad)
