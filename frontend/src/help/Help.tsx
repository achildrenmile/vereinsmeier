import { useEffect, useMemo, useRef, useState, type ReactNode } from 'react'
import { Link, useLocation, useParams } from 'react-router-dom'
import { articleForPath, ROLE_LABEL, search, type Article } from './article'
import { imageUrl, useArticles } from './articles'
import { ArticleClips } from './Clips'
import { parseMarkdown, plainText, type Inline } from './markdown'

function Inlines({ nodes, article }: { nodes: Inline[]; article: Article }): ReactNode {
  return nodes.map((n, i) => {
    switch (n.t) {
      case 'text': return n.v
      case 'code': return <code key={i}>{n.v}</code>
      case 'strong': return <strong key={i}><Inlines nodes={n.c} article={article} /></strong>
      case 'em': return <em key={i}><Inlines nodes={n.c} article={article} /></em>
      case 'link': return n.href.startsWith('/')
        ? <Link key={i} to={n.href}><Inlines nodes={n.c} article={article} /></Link>
        : <a key={i} href={n.href} target="_blank" rel="noopener noreferrer"><Inlines nodes={n.c} article={article} /></a>
      case 'img': {
        const src = imageUrl(article, n.src)
        return src ? <img key={i} className="help-img" src={src} alt={n.alt} loading="lazy" /> : <span key={i} className="muted">[Bild fehlt: {n.alt}]</span>
      }
    }
  })
}

/** An article body as React elements. Nothing is ever inserted as HTML. */
export function Body({ article }: { article: Article }) {
  const blocks = useMemo(() => parseMarkdown(article.body), [article.body])
  return <>{blocks.map((b, i) => {
    switch (b.t) {
      case 'h': return b.level === 2 ? <h2 key={i}><Inlines nodes={b.c} article={article} /></h2> : <h3 key={i}><Inlines nodes={b.c} article={article} /></h3>
      case 'p': return <p key={i}><Inlines nodes={b.c} article={article} /></p>
      case 'quote': return <p key={i} className="help-tip"><Inlines nodes={b.c} article={article} /></p>
      case 'pre': return <pre key={i}>{b.v}</pre>
      case 'ol': return <ol key={i}>{b.items.map((c, j) => <li key={j}><Inlines nodes={c} article={article} /></li>)}</ol>
      case 'ul': return <ul key={i}>{b.items.map((c, j) => <li key={j}><Inlines nodes={c} article={article} /></li>)}</ul>
    }
  })}</>
}

const roleText = (a: Article) => a.roles.map(r => ROLE_LABEL[r]).join(', ')

function ArticleView({ article, roles }: { article: Article; roles: string[] }) {
  const h1 = useRef<HTMLHeadingElement>(null)
  useEffect(() => { h1.current?.focus() }, [article.id])
  return (
    <article className="card help-article">
      <p className="help-back no-print"><Link to="/hilfe">‹ Alle Hilfetexte</Link></p>
      <h1 ref={h1} tabIndex={-1}>{article.title}</h1>
      <p className="muted">Für: {roleText(article)}{article.source === 'club' && ' · Hilfetext des Vereins'}</p>
      {article.video && <video className="help-video" controls preload="metadata" src={article.video}>Dein Browser kann dieses Video nicht abspielen.</video>}
      <ArticleClips articleId={article.id} roles={roles} />
      <Body article={article} />
      <p className="no-print help-actions">
        <button className="secondary" onClick={() => window.print()}>Drucken</button>
        {article.page && !article.page.includes(':') && article.page !== '/hilfe' && <Link className="tap" to={article.page}>Zur Seite</Link>}
      </p>
    </article>
  )
}

/** `/hilfe`: list and search of all articles for this login; `/hilfe/:id`: one article. */
export default function Help({ roles }: { roles: string[] }) {
  const { id } = useParams()
  const { articles, problems } = useArticles(roles)
  const [query, setQuery] = useState('')
  const shown = useMemo(() => search(articles, query, a => plainText(a.body)), [articles, query])
  if (id) {
    const a = articles.find(x => x.id === id)
    // The mounted articles arrive a moment after the built-in ones: do not claim "not found" too early.
    return a ? <ArticleView article={a} roles={roles} /> : <HelpMissing waiting={id.startsWith('club-')} />
  }
  const general = shown.filter(a => !a.page), onPages = shown.filter(a => a.page)
  return (
    <>
      <h1>Hilfe</h1>
      <section className="card">
        <label className="field"><span>Suchen</span><input type="search" value={query} onChange={e => setQuery(e.target.value)} placeholder="z. B. Beitrag oder Beleg" autoComplete="off" /></label>
        <p className="muted" role="status">{query.trim() ? `${shown.length} ${shown.length === 1 ? 'Hilfetext' : 'Hilfetexte'} gefunden.` : 'Du siehst die Hilfetexte, die zu deiner Funktion passen.'}</p>
        {!shown.length && <p>Dazu gibt es keinen Hilfetext. Versuche ein anderes Wort.</p>}
        {query.trim() ? <List items={shown} /> : <>
          {general.length > 0 && <><h2>Erste Schritte und Allgemeines</h2><List items={general} /></>}
          {onPages.length > 0 && <><h2>Hilfe zu den Seiten</h2><List items={onPages} /></>}
        </>}
        {problems.length > 0 && <p className="muted">Diese Dateien im Hilfeordner des Vereins konnten nicht gelesen werden: {problems.join('; ')}</p>}
      </section>
    </>
  )
}

const List = ({ items }: { items: Article[] }) => (
  <ul className="help-list">{items.map(a => (
    <li key={a.id}><Link to={`/hilfe/${a.id}`}>{a.title}</Link> <span className="muted">{roleText(a)}{a.source === 'club' && ' · Verein'}</span></li>
  ))}</ul>
)

const HelpMissing = ({ waiting }: { waiting: boolean }) => (
  <section className="card"><h1>Hilfe</h1>
    <p>{waiting ? 'Der Hilfetext wird geladen …' : 'Diesen Hilfetext gibt es nicht, oder er ist nicht für deine Funktion.'}</p>
    <p><Link to="/hilfe">Alle Hilfetexte</Link></p></section>
)

/** Button in the header: the article of the page you are on, otherwise the list. */
export function HelpButton({ roles }: { roles: string[] }) {
  const { articles } = useArticles(roles)
  const { pathname } = useLocation()
  const target = articleForPath(articles, pathname)
  return <Link className="help-button" to={target ? `/hilfe/${target.id}` : '/hilfe'} aria-label="Hilfe zu dieser Seite"><span aria-hidden="true">?</span> Hilfe</Link>
}

