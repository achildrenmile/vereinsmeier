// A small Markdown subset, written for the help articles. It produces a tree that React renders as elements, never as
// HTML text: raw HTML in an article is shown as plain text, links and images are checked here. No dependency on purpose:
// mounted articles of a club are untrusted files, and a general renderer would need a sanitizer on top.
//
// Supported: ## and ### headings, paragraphs, numbered and bulleted lists (one level, lines of an item may continue
// indented), > quotes, ``` code blocks, **bold**, *italic*, `code`, [text](link), ![alt](image).

export type Inline =
  | { t: 'text'; v: string }
  | { t: 'strong' | 'em'; c: Inline[] }
  | { t: 'code'; v: string }
  | { t: 'link'; href: string; c: Inline[] }
  | { t: 'img'; alt: string; src: string }

export type Block =
  | { t: 'h'; level: 2 | 3; c: Inline[] }
  | { t: 'p'; c: Inline[] }
  | { t: 'ol'; items: Inline[][] }
  | { t: 'ul'; items: Inline[][] }
  | { t: 'quote'; c: Inline[] }
  | { t: 'pre'; v: string }

/** Internal path (/…) or https link without credentials; everything else (javascript:, data:, http:, //host, …) is not a link. */
export function safeHref(raw: string): string | null {
  const href = raw.trim()
  if (/[\s\u0000-\u001f\u007f\\<>"'`]/.test(href)) return null
  if (href.startsWith('/')) return href.startsWith('//') ? null : href
  if (!/^https:\/\//i.test(href)) return null
  try {
    const u = new URL(href)
    return u.protocol === 'https:' && u.hostname && !u.username && !u.password ? href : null
  } catch { return null }
}

/** Image path relative to the help directory, e.g. `img/members.webp`: no scheme, no `..`, only picture files (no SVG). */
export function safeImage(raw: string): string | null {
  const src = raw.trim()
  return /^[A-Za-z0-9][A-Za-z0-9._\-/]*\.(png|jpe?g|webp|gif)$/i.test(src) && !src.includes('..') && !src.includes('//') ? src : null
}

export function parseInline(s: string): Inline[] {
  const out: Inline[] = []
  let text = ''
  const flush = () => { if (text) { out.push({ t: 'text', v: text }); text = '' } }
  for (let i = 0; i < s.length;) {
    const c = s[i], rest = s.slice(i)
    if (c === '\\' && i + 1 < s.length && /[\\`*_[\]()!#<>-]/.test(s[i + 1])) { text += s[i + 1]; i += 2; continue }
    if (c === '`') {
      const end = s.indexOf('`', i + 1)
      if (end > i + 1) { flush(); out.push({ t: 'code', v: s.slice(i + 1, end) }); i = end + 1; continue }
    }
    const image = /^!\[([^\]]*)\]\(([^()\s]+)\)/.exec(rest)
    if (image) {
      flush(); i += image[0].length
      const src = safeImage(image[2])
      if (src) out.push({ t: 'img', alt: image[1], src }); else text += image[1]
      continue
    }
    const link = /^\[([^\]]+)\]\(([^()]*)\)/.exec(rest)
    if (link) {
      flush(); i += link[0].length
      const href = safeHref(link[2])
      if (href) out.push({ t: 'link', href, c: parseInline(link[1]) }); else out.push(...parseInline(link[1]))
      continue
    }
    if (rest.startsWith('**')) {
      const end = s.indexOf('**', i + 2)
      if (end > i + 2) { flush(); out.push({ t: 'strong', c: parseInline(s.slice(i + 2, end)) }); i = end + 2; continue }
    }
    if (c === '*' && s[i + 1] !== ' ') {
      const end = s.indexOf('*', i + 1)
      if (end > i + 1 && s[end - 1] !== ' ') { flush(); out.push({ t: 'em', c: parseInline(s.slice(i + 1, end)) }); i = end + 1; continue }
    }
    text += c; i++
  }
  flush()
  return out
}

export function parseMarkdown(source: string): Block[] {
  const lines = source.replace(/\r\n?/g, '\n').split('\n')
  const blocks: Block[] = []
  let para: string[] = []
  const endPara = () => { if (para.length) { blocks.push({ t: 'p', c: parseInline(para.join(' ')) }); para = [] } }
  for (let i = 0; i < lines.length; i++) {
    const line = lines[i]
    if (!line.trim()) { endPara(); continue }
    if (/^```/.test(line)) {
      endPara()
      const code: string[] = []
      for (i++; i < lines.length && !/^```/.test(lines[i]); i++) code.push(lines[i])
      blocks.push({ t: 'pre', v: code.join('\n') })
      continue
    }
    const h = /^(#{1,6})[ \t]+(.+?)[ \t#]*$/.exec(line)
    if (h) { endPara(); blocks.push({ t: 'h', level: h[1].length >= 3 ? 3 : 2, c: parseInline(h[2]) }); continue }
    if (/^>/.test(line)) {
      endPara()
      const quote: string[] = []
      for (; i < lines.length && /^>/.test(lines[i]); i++) quote.push(lines[i].replace(/^>[ \t]?/, ''))
      i--
      blocks.push({ t: 'quote', c: parseInline(quote.join(' ')) })
      continue
    }
    const item = /^(\d{1,3}[.)]|[-*+])[ \t]+(.*)$/.exec(line)
    if (item) {
      endPara()
      const kind = /^\d/.test(item[1]) ? 'ol' : 'ul', items: string[] = []
      for (; i < lines.length; i++) {
        const m = /^(\d{1,3}[.)]|[-*+])[ \t]+(.*)$/.exec(lines[i])
        if (m && (/^\d/.test(m[1]) ? 'ol' : 'ul') === kind) items.push(m[2])
        else if (/^[ \t]+\S/.test(lines[i]) && items.length) items[items.length - 1] += ' ' + lines[i].trim()
        else break
      }
      i--
      blocks.push({ t: kind, items: items.map(parseInline) } as Block)
      continue
    }
    para.push(line.trim())
  }
  endPara()
  return blocks
}

const inlineText = (c: Inline[]): string => c.map(n => n.t === 'text' || n.t === 'code' ? n.v : n.t === 'img' ? n.alt : inlineText(n.c)).join('')

/** Plain text of an article body for the search. */
export function plainText(source: string): string {
  return parseMarkdown(source).map(b => {
    if (b.t === 'pre') return b.v
    if (b.t === 'ol' || b.t === 'ul') return b.items.map(inlineText).join('\n')
    return inlineText(b.c)
  }).join('\n')
}

/** All image paths and links of a body, for the CI check. */
export function references(source: string): { images: { alt: string; src: string }[]; links: string[] } {
  const images: { alt: string; src: string }[] = [], links: string[] = []
  const walk = (c: Inline[]) => c.forEach(n => {
    if (n.t === 'img') images.push({ alt: n.alt, src: n.src })
    else if (n.t === 'link') { links.push(n.href); walk(n.c) } else if (n.t === 'strong' || n.t === 'em') walk(n.c)
  })
  for (const b of parseMarkdown(source)) {
    if (b.t === 'ol' || b.t === 'ul') b.items.forEach(walk)
    else if (b.t !== 'pre') walk(b.c)
  }
  return { images, links }
}
