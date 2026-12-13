// Fails if a page of the app has no help article or an article is broken. Run by CI: `npm run check:help`.
// Pages are the <Route path="…"> entries of src/App.tsx; an article covers a route if its `page` is that route or a parent of it.
import { existsSync, readdirSync, readFileSync, statSync } from 'node:fs'
import { dirname, join } from 'node:path'
import { fileURLToPath } from 'node:url'
import { covers, parseArticle, type Article } from '../src/help/article.ts'
import { references } from '../src/help/markdown.ts'

const root = join(dirname(fileURLToPath(import.meta.url)), '..')
const helpDir = join(root, 'help')

export function routesOf(appSource: string): string[] {
  const routes = [...appSource.matchAll(/<Route\s+path="([^"]+)"/g)].map(m => m[1].replace(/\/\*$/, '') || '/')
  return [...new Set(routes)]
}

export type Report = { errors: string[]; articles: Article[] }

/** `files`: file name → content of help/*.md; `images`: names below help/img; `routes`: the routes of the app. */
export function check(files: Record<string, string>, images: string[], routes: string[]): Report {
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
  }
  for (const route of routes) {
    if (!articles.some(a => a.page && covers(a.page, route)))
      errors.push(`The page ${route} has no help article. Copy help/TEMPLATE.md.txt to help/<name>.md, set "page: ${route.replace(/\/:.*$/, '')}" and write the article (see README, "In-app help").`)
  }
  return { errors, articles }
}

function main() {
  const files: Record<string, string> = {}
  for (const f of readdirSync(helpDir).filter(f => f.endsWith('.md')).sort()) files[f] = readFileSync(join(helpDir, f), 'utf8')
  const imgDir = join(helpDir, 'img')
  const images = existsSync(imgDir) ? readdirSync(imgDir) : []
  const size = images.reduce((n, f) => n + statSync(join(imgDir, f)).size, 0)
  const { errors, articles } = check(files, images, routesOf(readFileSync(join(root, 'src/App.tsx'), 'utf8')))
  if (size > 3_000_000) errors.push(`help/img is ${(size / 1e6).toFixed(1)} MB; keep the images below 3 MB in total (WebP, small).`)
  if (errors.length) {
    console.error('Help check failed:\n' + errors.map(e => '  - ' + e).join('\n'))
    console.error('\nTemplate (help/TEMPLATE.md.txt):\n\n' + readFileSync(join(helpDir, 'TEMPLATE.md.txt'), 'utf8'))
    process.exit(1)
  }
  console.log(`Help check passed: ${articles.length} articles, ${images.length} images (${(size / 1e3).toFixed(0)} kB).`)
}

if (process.argv[1] === fileURLToPath(import.meta.url)) main()
