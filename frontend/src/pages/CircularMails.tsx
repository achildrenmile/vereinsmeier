import { useState } from 'react'
import { Link, Route, Routes, useNavigate, useParams } from 'react-router-dom'
import { api } from '../api'
import Editor from '../circular/Editor'
import SentMail from '../circular/SentMail'
import { kindText, mails, page, url, when, type CircularMail, type ListItem } from '../circular/model'
import { Badge, Card, ErrorBox, useLoad } from '../ui'
import '../circular/circular.css'

/** Circular mails to members (UC-N-01). */
export default function CircularMails() {
  return (
    <div className="circular">
      <Routes>
        <Route index element={<List />} />
        <Route path="neu" element={<Editor />} />
        <Route path=":id" element={<Detail />} />
      </Routes>
    </div>
  )
}

function Delivery({ m }: { m: ListItem }) {
  const d = m.delivery
  if (m.status === 'Draft') return <Badge>Entwurf</Badge>
  if (!d) return <Badge>Archiv</Badge>
  if (d.failed + d.unclear > 0) return <Badge tone="bad">{d.failed + d.unclear} nicht zugestellt</Badge>
  return d.waiting > 0 ? <Badge tone="warn">{d.waiting} warten noch</Badge> : <Badge tone="ok">verschickt</Badge>
}

function List() {
  const [list, error] = useLoad(() => api.get<ListItem[]>(url))
  const nav = useNavigate()
  return (
    <Card title="Rundschreiben" actions={<button onClick={() => nav(`${page}/neu`)}>Neues Rundschreiben</button>}>
      <p>Schreib allen oder ausgewählten Mitgliedern. Jede Person bekommt eine eigene E-Mail und sieht keine anderen Adressen. Einladungen zur Generalversammlung und Beitragsvorschreibungen verschickst du weiterhin bei den Sitzungen und Beiträgen.</p>
      <ErrorBox error={error} />
      {list?.length === 0 && <p className="muted">Noch keine Rundschreiben.</p>}
      {list?.map(m => <div key={m.id} className="choice">
        <div><Link className="tap" to={`${page}/${m.id}`}>{m.subject || '(ohne Betreff)'}</Link>
          <div className="muted">{kindText[m.kind]}, {m.status === 'Sent' ? `${mails(m.recipientCount)}, verschickt ${when(m.sentAt)} von ${m.sentBy}` : `zuletzt geändert ${when(m.updatedAt)} von ${m.updatedBy}`}</div></div>
        <Delivery m={m} />
      </div>)}
    </Card>
  )
}

function Detail() {
  const { id } = useParams()
  const [loaded, error, reload] = useLoad(() => api.get<CircularMail>(`${url}/${id}`), [id])
  const [sent, setSent] = useState<CircularMail | null>(null)
  const m = loaded?.status === 'Sent' ? loaded : sent?.id === id ? sent : loaded
  if (!m || m.id !== id) return <ErrorBox error={error} />
  return m.status === 'Sent' ? <SentMail m={m} reload={reload} /> : <Editor key={m.id} initial={m} onSent={s => { setSent(s); reload() }} />
}
