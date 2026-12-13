// Help clips (UC-H-02, ADR 0018). Pure code (no DOM, no React, no Node): used by the renderer (help/tools/render-clips.mjs),
// by scripts/check-help.ts, by the tests and by the web app (transcript). Keep imports with the .ts extension.

/** What a person sees: the accessible role of the thing a step points at. */
export const ROLES = ['button', 'link', 'textbox', 'combobox', 'checkbox', 'radio', 'heading', 'text', 'file'] as const
export type ClipRole = (typeof ROLES)[number]

/** `text` is any visible text (a row of a table); `file` is a file input, found by its label or by `nth`. */
export type Target = { role: ClipRole; name?: string; nth?: number }

/** One step. The subtitle `say` is the only text of the step, the action is what happens on the screen while it is shown. */
export type Step = {
  say: string
  /** Seconds the picture stays after the subtitle has been read (default 0). */
  hold?: number
  /** Wait until this text is visible before the picture is taken. */
  see?: string
} & (
  | { do?: undefined }
  | { do: 'goto'; path: string }
  | ({ do: 'click' | 'show' } & Target)
  | { do: 'fill' | 'select'; label: string; value: string; nth?: number }
  | { do: 'check'; label: string }
  | { do: 'upload'; label?: string; nth?: number; file: string }
)

export type ClipScript = {
  id: string
  title: string
  /** Id of the help article (file name below help/ without .md) the clip belongs to. */
  article: string
  /** Playlist of the Videos page ("einfuehrung" is the introduction) and the position in it. */
  playlist?: string
  order?: number
  /** `draft`: written down, but not checked against the real pages and not rendered yet. */
  status: 'ready' | 'draft'
  /** User of the development realm that is signed in before the recording starts; the login itself is never shown. */
  login: string
  viewport?: { width: number; height: number }
  /** Done before the recording, by other (or the same) logins, and not shown: for example the request that the clip then confirms. */
  prepare?: { login: string; steps: ({ do: 'goto'; path: string } | { do: 'click'; name: string } | { do: 'fill'; label: string; value: string } | { do: 'see'; text: string })[] }[]
  /** Width in CSS pixels of the part of the page the video zooms to (default 480: readable on a phone). */
  zoom?: number
  /** Route the clip starts on. */
  start: string
  /** Files in help/videos/seed/ with the invented data this clip needs on top of help/tools/seed.sql (the members). Only this clip is stale when one changes. */
  seed?: string[]
  /** Files of the web app (relative to frontend/) whose change makes the clip stale; their content is part of the hash. */
  sources?: string[]
  steps: Step[]
}

export const RENDERER_VERSION = 3
/** Part of the hash: a change of the encoder settings changes every clip. */
export const ENCODING = 'h264-high-crf30-10fps-yuv420p-mp4-faststart-no-audio'

const ID = /^[a-z0-9][a-z0-9-]{0,59}$/
const LOGIN = /^[a-z][a-z0-9_-]{0,30}$/
const PATH = /^\/[a-z0-9\-/]*$/
const FILE = /^[A-Za-z0-9][A-Za-z0-9._-]*$/
const SEED = /^[A-Za-z0-9][A-Za-z0-9._-]*\.sql$/
const SOURCE = /^[A-Za-z0-9_./-]+$/
export const STEP_KINDS = ['goto', 'click', 'show', 'fill', 'select', 'check', 'upload'] as const

export const MIN_STEP_SECONDS = 3
/** Subtitle reading speed in characters per second; slower than a fast reader, a clip is for people who look for the first time. */
export const READING_SPEED = 14
export const MIN_SECONDS = 20, MAX_SECONDS = 150, MAX_SAY = 150

/** Problems of a script as sentences for the person who writes it; empty if it is fine. The input is untrusted JSON. */
export function validateScript(input: unknown, fileName?: string): string[] {
  const e: string[] = []
  const s = input as Record<string, unknown> | null
  if (!s || typeof s !== 'object' || Array.isArray(s)) return ['The script is not a JSON object.']
  const text = (k: string, max: number) => typeof s[k] === 'string' && s[k] && (s[k] as string).length <= max
  if (!text('id', 60) || !ID.test(s.id as string)) e.push('id: lower case letters, digits and hyphens, at most 60.')
  else if (fileName !== undefined && fileName !== `${s.id}.clip.json`) e.push(`The file must be called ${s.id}.clip.json, not ${fileName}.`)
  if (!text('title', 120)) e.push('title: missing or longer than 120 characters.')
  if (!text('article', 60) || !ID.test(s.article as string)) e.push('article: the id of a help article (file name without .md).')
  if (s.status !== 'ready' && s.status !== 'draft') e.push('status: "ready" or "draft".')
  if (!text('login', 31) || !LOGIN.test(s.login as string)) e.push('login: the user of the development realm, for example "kassier".')
  if (!text('start', 100) || !PATH.test(s.start as string)) e.push('start: a route like /belege.')
  if (s.playlist !== undefined && (typeof s.playlist !== 'string' || !ID.test(s.playlist))) e.push('playlist: lower case name like "einfuehrung".')
  if (s.order !== undefined && !(Number.isInteger(s.order) && (s.order as number) >= 0 && (s.order as number) < 1e6)) e.push('order: a whole number.')
  const v = s.viewport as { width?: unknown; height?: unknown } | undefined
  if (v !== undefined && !(Number.isInteger(v?.width) && Number.isInteger(v?.height) && (v!.width as number) >= 360 && (v!.width as number) <= 1920
    && (v!.height as number) >= 360 && (v!.height as number) <= 1080 && (v!.width as number) % 2 === 0 && (v!.height as number) % 2 === 0)) e.push('viewport: even width 360–1920 and height 360–1080.')
  if (s.prepare !== undefined && !(Array.isArray(s.prepare) && s.prepare.every(x => x && LOGIN.test(x.login) && Array.isArray(x.steps) && x.steps.every((t: Record<string, unknown>) =>
    (t.do === 'goto' && typeof t.path === 'string' && PATH.test(t.path)) || (t.do === 'click' && typeof t.name === 'string')
    || (t.do === 'fill' && typeof t.label === 'string' && typeof t.value === 'string') || (t.do === 'see' && typeof t.text === 'string')))))
    e.push('prepare: a list of { login, steps } with the steps goto, click, fill, see.')
  if (s.zoom !== undefined && !(Number.isInteger(s.zoom) && (s.zoom as number) >= 320 && (s.zoom as number) <= 1280)) e.push('zoom: 320 to 1280.')
  if (s.sources !== undefined && !(Array.isArray(s.sources) && s.sources.every(x => typeof x === 'string' && SOURCE.test(x) && !x.includes('..') && !x.startsWith('/'))))
    e.push('sources: relative file names below frontend/.')
  if (s.seed !== undefined && !(Array.isArray(s.seed) && s.seed.every(x => typeof x === 'string' && SEED.test(x)))) e.push('seed: names of .sql files in help/videos/seed/.')
  if (!Array.isArray(s.steps) || !s.steps.length) { e.push('steps: at least one step.'); return e }
  s.steps.forEach((raw, i) => {
    const at = `steps[${i}]`, st = raw as Record<string, unknown>
    if (!st || typeof st !== 'object') { e.push(`${at}: not an object.`); return }
    if (typeof st.say !== 'string' || !st.say.trim()) e.push(`${at}.say: the subtitle is missing.`)
    else if (st.say.length > MAX_SAY) e.push(`${at}.say: ${st.say.length} characters; at most ${MAX_SAY}. Split the step.`)
    if (st.hold !== undefined && !(typeof st.hold === 'number' && st.hold >= 0 && st.hold <= 10)) e.push(`${at}.hold: 0 to 10 seconds.`)
    if (st.see !== undefined && (typeof st.see !== 'string' || !st.see)) e.push(`${at}.see: a text.`)
    const known = ['say', 'hold', 'see', 'do', 'role', 'name', 'nth', 'label', 'value', 'path', 'file']
    for (const k of Object.keys(st)) if (!known.includes(k)) e.push(`${at}: unknown entry "${k}".`)
    if (st.do === undefined) return
    if (!(STEP_KINDS as readonly string[]).includes(st.do as string)) { e.push(`${at}.do: one of ${STEP_KINDS.join(', ')}.`); return }
    const str = (k: string) => typeof st[k] === 'string' && (st[k] as string).length > 0 && (st[k] as string).length < 200
    if (st.nth !== undefined && !(Number.isInteger(st.nth) && (st.nth as number) >= 0 && (st.nth as number) < 50)) e.push(`${at}.nth: a small whole number.`)
    switch (st.do) {
      case 'goto': if (typeof st.path !== 'string' || !PATH.test(st.path)) e.push(`${at}.path: a route like /belege.`); break
      case 'click': case 'show':
        if (!(ROLES as readonly string[]).includes(st.role as string)) e.push(`${at}.role: one of ${ROLES.join(', ')}.`)
        else if (st.role !== 'file' && !str('name') && st.nth === undefined) e.push(`${at}.name: the visible name of the ${String(st.role)} (or nth, for one without a name).`)
        break
      case 'fill': case 'select': if (!str('label')) e.push(`${at}.label: the label of the field.`); if (typeof st.value !== 'string') e.push(`${at}.value: a text.`); break
      case 'check': if (!str('label')) e.push(`${at}.label: the text next to the checkbox.`); break
      case 'upload': if (typeof st.file !== 'string' || !FILE.test(st.file)) e.push(`${at}.file: a file name in help/videos/assets/.`); break
    }
  })
  return e
}

/** Names of the files in help/videos/assets/ that a script uploads. */
export const assetsOf = (s: ClipScript): string[] => [...new Set(s.steps.flatMap(x => (x.do === 'upload' ? [x.file] : [])))].sort()

/** How long a step is on screen, in milliseconds: the subtitle has to be readable, plus the extra time of the script. */
export function stepMillis(step: Step): number {
  const reading = Math.round((900 + (step.say.length / READING_SPEED) * 1000) / 100) * 100
  return Math.max(MIN_STEP_SECONDS * 1000, reading) + Math.round((step.hold ?? 0) * 1000)
}

export type Cue = { start: number; end: number; text: string }

/** The subtitles of a script: one cue per step, back to back. Times in milliseconds; this is also the timeline of the video. */
export function cuesOf(script: Pick<ClipScript, 'steps'>): Cue[] {
  let at = 0
  return script.steps.map(step => {
    const cue = { start: at, end: at + stepMillis(step), text: step.say.trim().replace(/\s+/g, ' ') }
    at = cue.end
    return cue
  })
}

export const durationOf = (script: Pick<ClipScript, 'steps'>) => cuesOf(script).at(-1)?.end ?? 0

/** Problems of the length: a clip is about one to two minutes, one task. */
export function lengthProblems(script: Pick<ClipScript, 'steps'>): string[] {
  const s = durationOf(script) / 1000
  return s < MIN_SECONDS ? [`The clip is ${s.toFixed(0)} s long; less than ${MIN_SECONDS} s is too short for a task. Add steps or merge it into another clip.`]
    : s > MAX_SECONDS ? [`The clip is ${s.toFixed(0)} s long; at most ${MAX_SECONDS} s. One clip is one task: split it.`] : []
}

/** Line breaks at about 42 characters, at most two lines per cue where the text allows it (a long word stays whole). */
export function wrap(text: string, width = 42): string {
  const lines: string[] = []
  let line = ''
  for (const word of text.split(' ')) {
    if (line && line.length + 1 + word.length > width) { lines.push(line); line = word } else line = line ? `${line} ${word}` : word
  }
  if (line) lines.push(line)
  return lines.join('\n')
}

const pad = (n: number, w = 2) => String(n).padStart(w, '0')
export function timestamp(ms: number): string {
  const t = Math.max(0, Math.round(ms))
  return `${pad(Math.floor(t / 3_600_000))}:${pad(Math.floor(t / 60_000) % 60)}:${pad(Math.floor(t / 1000) % 60)}.${pad(t % 1000, 3)}`
}

/** WebVTT text of a script. The same bytes for the same script. `&`, `<` and `>` are escaped as the format wants. */
export function toVtt(script: Pick<ClipScript, 'steps'>): string {
  const esc = (t: string) => t.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;')
  const body = cuesOf(script).map((c, i) => `${i + 1}\n${timestamp(c.start)} --> ${timestamp(c.end)}\n${esc(wrap(c.text))}`).join('\n\n')
  return `WEBVTT\nLanguage: de\n\n${body}\n`
}

const unesc = (t: string) => t.replace(/&lt;/g, '<').replace(/&gt;/g, '>').replace(/&amp;/g, '&')
const seconds = (h: string, m: string, s: string, ms: string) => (Number(h) * 3600 + Number(m) * 60 + Number(s)) * 1000 + Number(ms)

/** The cues of a WebVTT text (for the transcript below the video). Line breaks inside a cue become blanks. Tolerates what it does not know. */
export function parseVtt(vtt: string): Cue[] {
  const cues: Cue[] = []
  for (const block of vtt.replace(/\r\n?/g, '\n').split(/\n{2,}/)) {
    const lines = block.split('\n')
    const t = lines.findIndex(l => l.includes('-->'))
    if (t < 0) continue
    const m = /^(?:(\d+):)?(\d{2}):(\d{2})\.(\d{3})\s+-->\s+(?:(\d+):)?(\d{2}):(\d{2})\.(\d{3})/.exec(lines[t])
    if (!m) continue
    cues.push({ start: seconds(m[1] ?? '0', m[2], m[3], m[4]), end: seconds(m[5] ?? '0', m[6], m[7], m[8]), text: unesc(lines.slice(t + 1).join(' ').trim()) })
  }
  return cues
}

/** "1:25" for the list. */
export const clock = (ms: number) => `${Math.floor(ms / 60000)}:${pad(Math.floor(ms / 1000) % 60)}`

/** Canonical text of a value: object keys sorted, so that the order in the file does not matter for the hash. */
export function canonical(v: unknown): string {
  if (Array.isArray(v)) return `[${v.map(canonical).join(',')}]`
  if (v && typeof v === 'object') return `{${Object.keys(v).sort().map(k => `${JSON.stringify(k)}:${canonical((v as Record<string, unknown>)[k])}`).join(',')}}`
  return JSON.stringify(v)
}
