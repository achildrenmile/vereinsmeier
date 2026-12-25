// Fails if a page of the app has no help article or an article is broken. Run by CI: `npm run check:help`.
// Pages are the <Route path="…"> entries of src/App.tsx (with login) and src/PublicRoutes.tsx (without login); an article covers
// a route if its `page` is that route or a parent of it. Public pages need an article with `roles: [oeffentlich]`.
import { createHash } from 'node:crypto'
import { existsSync, readdirSync, readFileSync, statSync } from 'node:fs'
import { dirname, join } from 'node:path'
import { fileURLToPath } from 'node:url'
import { covers, parseArticle, PUBLIC_ROLE, type Article } from '../src/help/article.ts'
import { references } from '../src/help/markdown.ts'
import { assetsOf, lengthProblems, validateScript, type ClipScript } from '../src/help/clip.ts'

const root = join(dirname(fileURLToPath(import.meta.url)), '..')
const helpDir = join(root, 'help')
const videosDir = join(helpDir, 'videos')
/** The rendered clips that the API image ships (ADR 0018). */
const clipsDir = join(root, '..', 'help-clips')

export function routesOf(appSource: string): string[] {
  const routes = [...appSource.matchAll(/<Route\s+path="([^"]+)"/g)].map(m => m[1].replace(/\/\*$/, '') || '/')
  return [...new Set(routes)]
}

/** Paths that App.tsx compares by hand. Only the return address of the login may do so; a public page belongs into PublicRoutes.tsx. */
export const strayPaths = (appSource: string) =>
  [...appSource.matchAll(/\bpath(?:name)?\s*===?\s*'(\/[^']*)'/g)].map(m => m[1]).filter(p => p !== '/callback')

export type Report = { errors: string[]; articles: Article[] }

/** `files`: file name → content of help/videos/*.clip.json; `assets`: names below help/videos/assets; `exists`: whether a path below frontend/ exists. */
export type ClipInput = { files: Record<string, string>; assets: string[]; exists: (path: string) => boolean }

/** Every clip script is valid and points to an existing article, its source files and uploads exist, ids and playlist positions are unique (UC-H-02). */
export function checkClips(clips: ClipInput, articleIds: string[]): string[] {
  const errors: string[] = [], ids = new Map<string, string>(), positions = new Map<string, string>()
  for (const [name, source] of Object.entries(clips.files)) {
    const at = `help/videos/${name}`
    let script: ClipScript
    try { script = JSON.parse(source) } catch (e) { errors.push(`${at}: not valid JSON (${(e as Error).message}).`); continue }
    const problems = validateScript(script, name)
    if (problems.length) { errors.push(...problems.map(p => `${at}: ${p}`)); continue }
    if (!articleIds.includes(script.article)) errors.push(`${at}: article "${script.article}" does not exist; use the file name of an article in help/ without .md.`)
    if (ids.has(script.id)) errors.push(`${at}: id ${script.id} is also used by ${ids.get(script.id)}.`)
    ids.set(script.id, name)
    if (script.playlist) {
      const key = `${script.playlist}/${script.order ?? 0}`
      if (positions.has(key)) errors.push(`${at}: position ${script.order ?? 0} in the playlist ${script.playlist} is also used by ${positions.get(key)}.`)
      positions.set(key, name)
    }
    for (const src of script.sources ?? []) if (!clips.exists(src)) errors.push(`${at}: source file ${src} does not exist below frontend/.`)
    for (const f of script.seed ?? []) if (!clips.exists(`help/videos/seed/${f}`)) errors.push(`${at}: the seed file ${f} is not in help/videos/seed/.`)
    for (const a of assetsOf(script)) if (!clips.assets.includes(a)) errors.push(`${at}: the uploaded file ${a} is not in help/videos/assets/.`)
    if (script.status === 'ready') errors.push(...lengthProblems(script).map(p => `${at}: ${p}`))
  }
  return errors
}

/**
 * The rendered clips in help-clips/ are the set the API image ships (ADR 0018): every clip script has its mp4, vtt and json, the json carries the
 * id of the script and the article the app expects, nothing else is in the folder, and SHA256SUMS lists exactly these files with the right checksums.
 * `files`: file name → content (buffer) of everything in help-clips/. A clip that is merely stale is not an error here; render-clips.mjs --list shows it.
 */
export function checkShippedClips(files: Record<string, Buffer>, scripts: ClipScript[], articleIds: string[]): string[] {
  const errors: string[] = [], at = 'help-clips'
  const sums = new Map<string, string>()
  const sumFile = files['SHA256SUMS']
  if (!sumFile) errors.push(`${at}/SHA256SUMS is missing.`)
  else for (const line of sumFile.toString('utf8').split('\n').filter(l => l.trim())) {
    const m = /^([0-9a-f]{64}) [ *](\S+)$/.exec(line)
    if (m) sums.set(m[2], m[1]); else errors.push(`${at}/SHA256SUMS: cannot read the line "${line}".`)
  }
  const expected = new Set<string>(['SHA256SUMS'])
  for (const s of scripts) {
    for (const ext of ['mp4', 'vtt', 'json']) {
      const name = `${s.id}.${ext}`
      expected.add(name)
      if (!files[name]) { errors.push(`${at}/${name} is missing (every clip script needs mp4, vtt and json).`); continue }
      const sum = sums.get(name)
      if (!sum) errors.push(`${at}/SHA256SUMS has no line for ${name}.`)
      else if (sum !== createHash('sha256').update(files[name]).digest('hex')) errors.push(`${at}/${name} does not match its checksum in SHA256SUMS.`)
    }
    if (!files[`${s.id}.json`]) continue
    try {
      const meta = JSON.parse(files[`${s.id}.json`].toString('utf8'))
      if (meta.id !== s.id) errors.push(`${at}/${s.id}.json: id is "${meta.id}", the app expects "${s.id}".`)
      if (meta.article !== s.article) errors.push(`${at}/${s.id}.json: article is "${meta.article}", the script says "${s.article}".`)
      if (!articleIds.includes(meta.article)) errors.push(`${at}/${s.id}.json: article "${meta.article}" is not a help article.`)
      if (!/^[0-9a-f]{16,64}$/.test(String(meta.hash))) errors.push(`${at}/${s.id}.json: hash is missing or not hexadecimal.`)
      if (!(meta.duration > 0 && meta.duration <= 3600)) errors.push(`${at}/${s.id}.json: duration is not valid.`)
    } catch (e) { errors.push(`${at}/${s.id}.json: not valid JSON (${(e as Error).message}).`) }
  }
  for (const name of Object.keys(files)) if (!expected.has(name)) errors.push(`${at}/${name} belongs to no clip script (delete it or add the script).`)
  for (const name of sums.keys()) if (!expected.has(name)) errors.push(`${at}/SHA256SUMS lists ${name}, which belongs to no clip script.`)
  return errors
}

/** `files`: file name → content of help/*.md; `images`: names below help/img; `routes`: the routes behind the login; `publicRoutes`: those without. */
export function check(files: Record<string, string>, images: string[], routes: string[], clips?: ClipInput, publicRoutes: string[] = []): Report {
  const errors: string[] = [], articles: Article[] = []
  for (const [name, source] of Object.entries(files)) {
    const id = name.replace(/\.md$/, '')
    if (!/^[a-z0-9][a-z0-9-]*\.md$/.test(name)) errors.push(`help/${name}: use a file name of lower case letters, digits and hyphens.`)
    const p = parseArticle(source, id, 'builtin')
    if (!p.ok) { errors.push(`help/${name}: ${p.error}`); continue }
    articles.push(p.article)
    const { images: used, links } = references(p.article.body)
    for (const img of used) {
      if (!img.src.startsWith('img/') || !images.includes(img.src.slice(4))) errors.push(`help/${name}: image ${img.src} does not exist in help/img/.`)
      if (!img.alt.trim()) errors.push(`help/${name}: image ${img.src} has no alt text.`)
    }
    for (const l of links) if (l.startsWith('/hilfe/') && !(l.slice(7) + '.md' in files)) errors.push(`help/${name}: link ${l} points to no article.`)
    if (p.article.roles.includes(PUBLIC_ROLE))
      for (const l of links) if (l.startsWith('/') && !publicRoutes.includes(l)) errors.push(`help/${name}: link ${l} leads behind the login; a public article links only to public pages.`)
  }
  const missing = (route: string, open: boolean) => {
    if (articles.some(a => a.page && covers(a.page, route) && a.roles.includes(PUBLIC_ROLE) === open)) return
    errors.push(`The ${open ? 'public page' : 'page'} ${route} has no help article. Copy help/TEMPLATE.md.txt to help/<name>.md, set "page: ${route.replace(/\/:.*$/, '')}"${open ? ` and "roles: [${PUBLIC_ROLE}]"` : ''} and write the article (see README, "In-app help").`)
  }
  for (const route of routes) missing(route, false)
  for (const route of publicRoutes) missing(route, true)
  if (clips) errors.push(...checkClips(clips, articles.map(a => a.id)))
  return { errors, articles }
}

function main() {
  const files: Record<string, string> = {}
  for (const f of readdirSync(helpDir).filter(f => f.endsWith('.md')).sort()) files[f] = readFileSync(join(helpDir, f), 'utf8')
  const imgDir = join(helpDir, 'img')
  const images = existsSync(imgDir) ? readdirSync(imgDir) : []
  const size = images.reduce((n, f) => n + statSync(join(imgDir, f)).size, 0)
  const clipFiles: Record<string, string> = {}
  if (existsSync(videosDir)) for (const f of readdirSync(videosDir).filter(f => f.endsWith('.clip.json')).sort()) clipFiles[f] = readFileSync(join(videosDir, f), 'utf8')
  const assetsDir = join(videosDir, 'assets')
  const assets = existsSync(assetsDir) ? readdirSync(assetsDir) : []
  const app = readFileSync(join(root, 'src/App.tsx'), 'utf8')
  const { errors, articles } = check(files, images, routesOf(app),
    { files: clipFiles, assets, exists: p => !p.includes('..') && existsSync(join(root, p)) },
    routesOf(readFileSync(join(root, 'src/PublicRoutes.tsx'), 'utf8')))
  for (const p of strayPaths(app)) errors.push(`src/App.tsx compares the path with ${p}: list a public page in src/PublicRoutes.tsx, a page behind the login as a <Route>.`)
  const scripts = Object.values(clipFiles).map(src => JSON.parse(src) as ClipScript)
  const shipped: Record<string, Buffer> = {}
  if (existsSync(clipsDir)) for (const f of readdirSync(clipsDir)) shipped[f] = readFileSync(join(clipsDir, f))
  errors.push(...checkShippedClips(shipped, scripts, articles.map(a => a.id)))
  const assetSize = assets.reduce((n, f) => n + statSync(join(assetsDir, f)).size, 0)
  if (assetSize > 1_000_000) errors.push(`help/videos/assets is ${(assetSize / 1e6).toFixed(1)} MB; the files uploaded in clips must stay small (below 1 MB in total).`)
  if (size > 3_000_000) errors.push(`help/img is ${(size / 1e6).toFixed(1)} MB; keep the images below 3 MB in total (WebP, small).`)
  if (errors.length) {
    console.error('Help check failed:\n' + errors.map(e => '  - ' + e).join('\n'))
    console.error('\nTemplate (help/TEMPLATE.md.txt):\n\n' + readFileSync(join(helpDir, 'TEMPLATE.md.txt'), 'utf8'))
    process.exit(1)
  }
  console.log(`Help check passed: ${articles.length} articles, ${images.length} images (${(size / 1e3).toFixed(0)} kB), ${Object.keys(clipFiles).length} clip scripts.`)
}

if (process.argv[1] === fileURLToPath(import.meta.url)) main()
