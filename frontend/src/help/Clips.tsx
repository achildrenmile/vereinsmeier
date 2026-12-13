import { useEffect, useMemo, useRef, useState } from 'react'
import { Link, NavLink } from 'react-router-dom'
import { fetchMedia, api } from '../api'
import { useArticles } from './articles'
import { clock, parseVtt, type Cue } from './clip'

/** A help clip as the API lists it (ADR 0018). The clips are files the operator provides; without them the list is empty. */
export type Clip = { id: string; title: string; article: string; playlist: string | null; order: number; duration: number; bytes: number; hash: string }

let loaded: Promise<Clip[]> | null = null
/** All clips of this installation, once per page load. An error counts as "no clips": the help works without them. */
export function loadClips(): Promise<Clip[]> {
  loaded ??= api.get<Clip[]>('/api/help/videos').then(l => (Array.isArray(l) ? l : [])).catch(() => [])
  return loaded
}

/** The clips this login may see: those of an article the login can read, in the order of the playlist, then of the articles. */
export function useClips(roles: string[]): Clip[] {
  const [all, setAll] = useState<Clip[]>([])
  const { articles } = useArticles(roles)
  useEffect(() => { let alive = true; loadClips().then(c => { if (alive) setAll(c) }); return () => { alive = false } }, [])
  return useMemo(() => {
    const rank = new Map(articles.map((a, i) => [a.id, i]))
    return all.filter(c => rank.has(c.article))
      .sort((a, b) => (a.playlist === null ? 1 : 0) - (b.playlist === null ? 1 : 0) || a.order - b.order || rank.get(a.article)! - rank.get(b.article)!)
  }, [all, articles])
}

type Loaded = { video: string; captions: string; cues: Cue[] }

/** The file and the subtitles come with the sign-in (an img or video element cannot send it), so they are fetched and played from memory. */
function useClipFiles(clip: Clip): { files: Loaded | null; failed: boolean } {
  const [state, setState] = useState<{ id: string; files: Loaded | null; failed: boolean }>({ id: clip.id, files: null, failed: false })
  useEffect(() => {
    let alive = true
    const made: string[] = []
    const url = (b: Blob) => { const u = URL.createObjectURL(b); made.push(u); return u }
    ;(async () => {
      const base = `/api/help/videos/${encodeURIComponent(clip.id)}`
      const [video, captions] = await Promise.all([fetchMedia(`${base}/video?v=${clip.hash}`), fetchMedia(`${base}/captions?v=${clip.hash}`)])
      const vtt = await captions.text()
      const files = { video: url(await video.blob()), captions: url(new Blob([vtt], { type: 'text/vtt' })), cues: parseVtt(vtt) }
      if (alive) setState({ id: clip.id, files, failed: false }); else made.forEach(URL.revokeObjectURL)
    })().catch(() => { if (alive) setState({ id: clip.id, files: null, failed: true }) })
    return () => { alive = false; made.forEach(URL.revokeObjectURL) }
  }, [clip.id, clip.hash])
  return state.id === clip.id ? state : { files: null, failed: false }
}

/**
 * Native controls (keyboard, full screen, speed), subtitles on by default, no autoplay, the text of the clip below it.
 * The size follows the width: at 360 px the video fills the screen.
 */
export function ClipPlayer({ clip, headingLevel = 1 }: { clip: Clip; headingLevel?: 1 | 2 }) {
  const { files, failed } = useClipFiles(clip)
  const video = useRef<HTMLVideoElement>(null)
  const Heading = headingLevel === 1 ? 'h2' : 'h3'
  const showCaptions = () => { for (const t of Array.from(video.current?.textTracks ?? [])) t.mode = 'showing' }
  if (failed) return <p className="warning" role="alert">Das Video „{clip.title}“ konnte nicht geladen werden. Der Hilfetext unten gilt auch ohne Video.</p>
  if (!files) return <p className="muted" role="status">Video „{clip.title}“ wird geladen …</p>
  return (
    <figure className="clip">
      <video ref={video} className="help-video" controls preload="metadata" playsInline aria-label={clip.title} src={files.video} onLoadedMetadata={showCaptions}>
        <track kind="subtitles" srcLang="de" label="Deutsch" src={files.captions} default />
        Dein Browser kann dieses Video nicht abspielen. Der Text zum Video steht darunter.
      </video>
      <figcaption className="muted">{clip.title} · {clock(clip.duration * 1000)} Min. · Untertitel sind eingeschaltet</figcaption>
      <Heading className="clip-transcript-title">Text zum Video</Heading>
      <ol className="clip-transcript">{files.cues.map((c, i) => (
        <li key={i}><button type="button" className="link" onClick={() => { const v = video.current; if (v) { v.currentTime = c.start / 1000 + 0.05; v.focus() } }}
          aria-label={`Zu ${clock(c.start)} springen`}>{clock(c.start)}</button><span>{c.text}</span></li>))}</ol>
    </figure>
  )
}

/** In an article: the clips that belong to it, nothing if there are none. */
export function ArticleClips({ articleId, roles }: { articleId: string; roles: string[] }) {
  const mine = useClips(roles).filter(c => c.article === articleId)
  if (!mine.length) return null
  return <section aria-label="Video zu diesem Hilfetext">{mine.map(c => <ClipPlayer key={c.id} clip={c} />)}
    <p className="muted"><Link to="/videos">Alle Videos</Link></p></section>
}

/** `/videos`: the playlist of the introduction and the other clips. */
export default function Videos({ roles }: { roles: string[] }) {
  const clips = useClips(roles)
  const { articles } = useArticles(roles)
  const [id, setId] = useState<string | null>(null)
  const [ready, setReady] = useState(false)
  useEffect(() => { let alive = true; loadClips().then(() => { if (alive) setReady(true) }); return () => { alive = false } }, [])
  const title = (a: string) => articles.find(x => x.id === a)?.title ?? a
  const current = clips.find(c => c.id === id) ?? null
  const intro = clips.filter(c => c.playlist === 'einfuehrung'), others = clips.filter(c => c.playlist !== 'einfuehrung')
  const next = current && current.playlist === 'einfuehrung' ? intro[intro.indexOf(current) + 1] : undefined
  const item = (c: Clip, n?: number) => (
    <li key={c.id}>
      <button type="button" className="link" aria-current={c.id === id ? 'true' : undefined} onClick={() => setId(c.id)}>{n ? `${n}. ` : ''}{c.title}</button>
      <span className="muted"> {clock(c.duration * 1000)} Min. · Hilfetext <Link to={`/hilfe/${c.article}`}>{title(c.article)}</Link></span>
    </li>)
  return (
    <>
      <h1>Videos</h1>
      <section className="card">
        {!ready && <p className="muted" role="status">Videos werden gesucht …</p>}
        {ready && !clips.length && <p>Für diese Installation sind noch keine Videos eingerichtet. Die Hilfetexte findest du unter <Link to="/hilfe">Hilfe</Link>.</p>}
        {current && <div aria-live="polite"><ClipPlayer key={current.id} clip={current} headingLevel={2} />
          {next && <p><button type="button" onClick={() => setId(next.id)}>Weiter: {next.title}</button></p>}</div>}
        {intro.length > 0 && <><h2>Einführung</h2><p className="muted">Kurze Videos für den Anfang, in dieser Reihenfolge. Jedes zeigt eine Aufgabe in ein bis zwei Minuten.</p>
          <ol className="help-list clip-list">{intro.map((c, i) => item(c, i + 1))}</ol></>}
        {others.length > 0 && <><h2>Weitere Videos</h2><ul className="help-list clip-list">{others.map(c => item(c))}</ul></>}
      </section>
    </>
  )
}

/** The menu entry; only there if this installation has clips for this login. */
export function VideosNavLink({ roles }: { roles: string[] }) {
  return useClips(roles).length > 0 ? <NavLink to="/videos">Videos</NavLink> : null
}
