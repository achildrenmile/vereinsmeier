import { useEffect, useState } from 'react'
import { isFinance, isPraesidium } from '../auth'
import { byOrder, parseArticle, PUBLIC_ROLE, type Article, type HelpRole } from './article'

// Built-in articles: every help/*.md of the repository is part of the build, no code change needed.
const files = import.meta.glob('../../help/*.md', { query: '?raw', import: 'default', eager: true }) as Record<string, string>
const pictures = import.meta.glob('../../help/img/*.{webp,png,jpg,jpeg,gif}', { query: '?url', import: 'default', eager: true }) as Record<string, string>

const builtin: Article[] = []
for (const [path, source] of Object.entries(files)) {
  const id = path.slice(path.lastIndexOf('/') + 1).replace(/\.md$/, '')
  const p = parseArticle(source, id, 'builtin')
  if (p.ok) builtin.push(p.article); else console.error(`Hilfetext ${id}: ${p.error}`)
}

/** Where an image of an article is loaded from: the build for built-in articles, /club/help/ for mounted ones. */
export function imageUrl(article: Article, src: string): string | null {
  return article.source === 'builtin' ? (pictures[`../../help/${src}`] ?? null) : `/club/help/${src}`
}

/** What a login may read: the Präsidium counts as finance, as everywhere in the app. */
export function helpRoles(roles: string[]): HelpRole[] {
  const out: HelpRole[] = []
  if (roles.includes('mitglied')) out.push('mitglied')
  if (isFinance(roles)) out.push('kassier')
  if (isPraesidium(roles)) out.push('praesidium')
  if (roles.includes('rechnungspruefer')) out.push('rechnungspruefer')
  return out
}

export type ClubHelp = { articles: Article[]; problems: string[] }
const MAX_FILES = 100, MAX_BYTES = 100_000
let club: Promise<ClubHelp> | null = null

/**
 * Articles a club mounts below /club/help/ (same directory as config.json). The web server lists the directory as JSON
 * (autoindex); without such a directory the list is empty. The files are untrusted: only the checked Markdown subset is shown.
 */
export function loadClubHelp(): Promise<ClubHelp> {
  club ??= (async () => {
    const result: ClubHelp = { articles: [], problems: [] }
    try {
      const r = await fetch('/club/help/', { headers: { Accept: 'application/json' } })
      if (!r.ok || !(r.headers.get('content-type') ?? '').includes('json')) return result
      const names = ((await r.json()) as { name?: unknown; type?: unknown }[])
        .filter(f => f.type === 'file' && typeof f.name === 'string' && /^[A-Za-z0-9][A-Za-z0-9._-]*\.md$/.test(f.name)).map(f => f.name as string).slice(0, MAX_FILES)
      await Promise.all(names.map(async name => {
        try {
          const f = await fetch(`/club/help/${encodeURIComponent(name)}`)
          const text = f.ok ? await f.text() : ''
          if (!f.ok || text.length > MAX_BYTES) throw new Error(f.ok ? 'Die Datei ist zu groß.' : `Antwort ${f.status}`)
          const p = parseArticle(text, 'club-' + name.replace(/\.md$/, ''), 'club')
          if (p.ok) result.articles.push(p.article); else result.problems.push(`${name}: ${p.error}`)
        } catch (e) { result.problems.push(`${name}: ${(e as Error).message}`) }
      }))
    } catch { /* no club articles */ }
    result.articles.sort(byOrder); result.problems.sort()
    return result
  })()
  return club
}

/** The articles this login may read: built-in and mounted, filtered by role. */
export const useArticles = (roles: string[]) => useArticlesFor(helpRoles(roles))

/** The articles of the pages without login: only those written for everybody. */
export const usePublicArticles = () => useArticlesFor([PUBLIC_ROLE])

function useArticlesFor(mine: HelpRole[]): { articles: Article[]; problems: string[] } {
  const [mounted, setMounted] = useState<ClubHelp>({ articles: [], problems: [] })
  useEffect(() => { let alive = true; loadClubHelp().then(c => { if (alive) setMounted(c) }); return () => { alive = false } }, [])
  const allowed = (a: Article) => a.roles.some(r => mine.includes(r))
  return { articles: [...builtin, ...mounted.articles].filter(allowed).sort(byOrder), problems: mounted.problems }
}
