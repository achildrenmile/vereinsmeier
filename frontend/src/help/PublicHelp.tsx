import { useRef } from 'react'
import { useLocation } from 'react-router-dom'
import { articleForPath } from './article'
import { usePublicArticles } from './articles'
import { Body } from './Help'

/**
 * Help button of a page without login. The text opens on the page itself (a dialog): leaving the page would lose what was
 * typed into the form and the token of a link from a mail.
 */
export default function PublicHelp() {
  const { articles } = usePublicArticles()
  const { pathname } = useLocation()
  const dialog = useRef<HTMLDialogElement>(null)
  const article = articleForPath(articles, pathname)
  if (!article) return null
  return (
    <div className="public-help no-print">
      <button type="button" className="secondary" aria-haspopup="dialog" onClick={() => dialog.current?.showModal()}><span aria-hidden="true">?</span> Hilfe</button>
      <dialog ref={dialog} className="help-article" aria-labelledby="public-help-title">
        <h1 id="public-help-title">{article.title}</h1>
        <Body article={article} />
        <button type="button" onClick={() => dialog.current?.close()}>Schließen</button>
      </dialog>
    </div>
  )
}
