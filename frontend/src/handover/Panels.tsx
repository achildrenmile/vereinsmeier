import { Link } from 'react-router-dom'
import { api, date, openFile } from '../api'
import { Badge, Card, useLoad } from '../ui'
import { reasons, type Checklist } from './model'

/** Dashboard: single holders, handovers that are open after the end. */
export function HandoverWarnings() {
  const [w] = useLoad(() => api.get<{ warnings: string[] }>('/api/handover/warnings'))
  if (!w || w.warnings.length === 0) return null
  return (
    <Card title="Übergabe" actions={<Link className="tap" to="/uebergabe">Zur Übergabe</Link>}>
      {w.warnings.map(x => <p key={x} className="warning">{x}</p>)}
    </Card>
  )
}

/** The departing person sees the own checklist; the Präsidium works on it. */
export function MyHandover() {
  const [lists] = useLoad(() => api.get<Checklist[]>('/api/me/handover'))
  if (!lists?.length) return null
  return (
    <Card title="Meine Übergabe">
      {lists.map(l => <div key={l.id} className="entry">
        <p><Badge>{reasons[l.reason] ?? l.reason}{l.function ? `: ${l.function}` : ''}</Badge>{' '}
          {l.status === 'Open' ? <Badge tone={l.open > 0 ? 'warn' : 'ok'}>{l.open} offen</Badge> : <Badge tone="ok">abgeschlossen am {date(l.closedOn)}</Badge>}</p>
        <ul>{l.items.map(i => <li key={i.id}>{i.title}: {i.state === 'Done' ? `übergeben am ${date(i.doneOn)}` : i.state === 'Noted' ? 'nicht übergeben' : 'offen'}{i.successor ? `, Nachfolge ${i.successor.name}` : ''}{i.note ? ` (${i.note})` : ''}</li>)}</ul>
        <button className="link" onClick={() => openFile(`/api/me/handover/${l.id}/record.pdf`)}>Protokoll (PDF)</button>
      </div>)}
      <p className="muted">Die Übergabe erledigt das Präsidium mit dir. Passwörter und PINs gibst du persönlich weiter, nicht über die App.</p>
    </Card>
  )
}
