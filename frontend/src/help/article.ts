// Pure code (no DOM, no React): also used by scripts/check-help.ts and the tests, so keep imports with the .ts extension.

/**
 * Who an article is for. `kassier` also covers the Präsidium (the app treats the Präsidium as finance), see helpRoles().
 * `oeffentlich`: the help of a page without login; it is shown to everybody there and never mixed with other roles.
 */
export const PUBLIC_ROLE = 'oeffentlich'
export const ROLES = ['mitglied', 'kassier', 'praesidium', 'rechnungspruefer', PUBLIC_ROLE] as const
export type HelpRole = (typeof ROLES)[number]

export const ROLE_LABEL: Record<HelpRole, string> = {
  mitglied: 'Mitglieder',
  kassier: 'Kassier',
  praesidium: 'Präsidium',
  rechnungspruefer: 'Rechnungsprüfer/innen',
  oeffentlich: 'Alle, ohne Anmeldung',
}

export type Article = {
  /** From the file name; mounted articles of a club start with `club-`. */
  id: string
  title: string
  roles: HelpRole[]
  /** The route this article belongs to (e.g. `/mitglieder`); null for general articles like "Erste Schritte". */
  page: string | null
  order: number
  /** Optional video of the same origin (below /club/). */
  video: string | null
  body: string
  source: 'builtin' | 'club'
}

export type Parsed = { ok: true; article: Article } | { ok: false; error: string }

const KEYS = ['title', 'roles', 'page', 'order', 'video']
const PAGE = /^\/[a-z0-9\-/]*$/
const VIDEO = /^\/club\/[A-Za-z0-9._\-/]+\.(mp4|webm)$/

/** `---` block of simple `key: value` lines, then the Markdown body. */
export function splitFrontMatter(source: string): { meta: Map<string, string>; body: string } | null {
  const text = source.replace(/^﻿/, '').replace(/\r\n?/g, '\n')
  const m = /^---[ \t]*\n([\s\S]*?)\n---[ \t]*(?:\n|$)/.exec(text)
  if (!m) return null
  const meta = new Map<string, string>()
  for (const line of m[1].split('\n')) {
    if (!line.trim() || line.trimStart().startsWith('#')) continue
    const kv = /^([A-Za-z]+):[ \t]*(.*)$/.exec(line)
    if (!kv) throw new Error(`Zeile im Kopf nicht lesbar: "${line.slice(0, 60)}"`)
    meta.set(kv[1], unquote(kv[2].trim()))
  }
  return { meta, body: text.slice(m[0].length) }
}

const unquote = (v: string) => (/^(["']).*\1$/.test(v) && v.length >= 2 ? v.slice(1, -1) : v)

export function parseArticle(source: string, id: string, origin: 'builtin' | 'club'): Parsed {
  let split
  try { split = splitFrontMatter(source) } catch (e) { return { ok: false, error: (e as Error).message } }
  if (!split) return { ok: false, error: 'Der Kopf zwischen zwei Zeilen "---" fehlt.' }
  const { meta, body } = split
  const unknown = [...meta.keys()].filter(k => !KEYS.includes(k))
  if (unknown.length) return { ok: false, error: `Unbekannter Eintrag im Kopf: ${unknown.join(', ')}` }
  const title = meta.get('title') ?? ''
  if (!title || title.length > 120) return { ok: false, error: 'title fehlt oder ist länger als 120 Zeichen.' }
  const rolesText = meta.get('roles')
  if (rolesText === undefined) return { ok: false, error: 'roles fehlt.' }
  const names = rolesText.replace(/^\[|\]$/g, '').split(',').map(s => s.trim()).filter(Boolean)
  const bad = names.filter(n => !(ROLES as readonly string[]).includes(n))
  if (!names.length || bad.length) return { ok: false, error: `roles: erlaubt sind ${ROLES.join(', ')}${bad.length ? `; unbekannt: ${bad.join(', ')}` : ''}.` }
  if (names.includes(PUBLIC_ROLE) && names.some(n => n !== PUBLIC_ROLE)) return { ok: false, error: `roles: ${PUBLIC_ROLE} steht allein, der Text ist ohne Anmeldung sichtbar.` }
  const pageText = meta.get('page')
  if (pageText === undefined) return { ok: false, error: 'page fehlt (leer lassen für einen allgemeinen Text).' }
  if (pageText && !PAGE.test(pageText)) return { ok: false, error: `page muss ein Pfad wie /mitglieder sein, nicht "${pageText}".` }
  const orderText = meta.get('order')
  if (orderText === undefined || !/^\d{1,6}$/.test(orderText)) return { ok: false, error: 'order fehlt oder ist keine ganze Zahl.' }
  const video = meta.get('video') || null
  if (video && !VIDEO.test(video)) return { ok: false, error: 'video muss ein Pfad wie /club/help/video.mp4 sein.' }
  const page = pageText && pageText.length > 1 ? pageText.replace(/\/+$/, '') : pageText || null
  return { ok: true, article: { id, title, roles: [...new Set(names)] as HelpRole[], page, order: Number(orderText), video, body, source: origin } }
}

/** Article for a path: the longest `page` that is the path or a parent of it ("/" only matches the start page itself). */
export function articleForPath(articles: Article[], pathname: string): Article | null {
  const path = pathname.length > 1 ? pathname.replace(/\/+$/, '') : pathname
  let best: Article | null = null
  for (const a of articles) {
    if (!a.page) continue
    const hit = path === a.page || (a.page !== '/' && path.startsWith(a.page + '/'))
    if (hit && (!best || a.page.length > best.page!.length || (a.page.length === best.page!.length && a.order < best.order))) best = a
  }
  return best
}

/** The route a page pattern like `/antraege/:id` is covered by: the article whose page is the same or a parent. */
export const covers = (page: string, route: string) => route === page || (page !== '/' && route.startsWith(page + '/'))

/** Lower case, without accents, ß as ss: "Prüfung" is found with "pruefung" or "prufung". */
export const fold = (s: string) =>
  s.toLowerCase().replace(/ß/g, 'ss').replace(/ä/g, 'a').replace(/ö/g, 'o').replace(/ü/g, 'u').replace(/ae|oe|ue/g, m => m[0]).normalize('NFD').replace(/\p{M}/gu, '')

/** Articles that contain every search word (title or text), title hits first, then by order. */
export function search(articles: Article[], query: string, plain: (a: Article) => string): Article[] {
  const words = fold(query).split(/\s+/).filter(Boolean)
  if (!words.length) return [...articles].sort(byOrder)
  const scored: [number, Article][] = []
  for (const a of articles) {
    const title = fold(a.title), text = fold(plain(a))
    if (!words.every(w => title.includes(w) || text.includes(w))) continue
    scored.push([words.filter(w => title.includes(w)).length, a])
  }
  return scored.sort((x, y) => y[0] - x[0] || byOrder(x[1], y[1])).map(s => s[1])
}

export const byOrder = (a: Article, b: Article) => a.order - b.order || a.title.localeCompare(b.title, 'de')
