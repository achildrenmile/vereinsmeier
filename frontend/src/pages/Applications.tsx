import { useState } from 'react'
import { Link, useNavigate } from 'react-router-dom'
import { api, date, eur } from '../api'
import { statusText, useFormOpen, type ApplicationStatus, type ListItem } from '../applications/model'
import PaperForm from '../applications/PaperForm'
import { Badge, Card, ErrorBox, useLoad } from '../ui'

/** "Open" is everything that still needs somebody: a decision, a payment or a payment to confirm. */
const isOpen = (a: ListItem) => a.status === 'Applied' || a.status === 'Accepted' || a.suggestedPayments > 0

/** Membership applications for the Präsidium (UC-M-02). */
export default function Applications() {
  const nav = useNavigate()
  const [filter, setFilter] = useState<ApplicationStatus | 'open' | ''>('open')
  const [paper, setPaper] = useState(false)
  const formOpen = useFormOpen()
  const query = filter && filter !== 'open' ? `?status=${filter}` : ''
  const [items, error, reload] = useLoad(() => api.get<ListItem[]>(`/api/membership-applications${query}`), [query])
  const shown = (items ?? []).filter(a => filter !== 'open' || isOpen(a))

  return (
    <>
      <Card title="Anträge" actions={
        <select aria-label="Status" value={filter} onChange={e => setFilter(e.target.value as typeof filter)}>
          <option value="open">offen</option>
          {Object.entries(statusText).map(([key, [label]]) => <option key={key} value={key}>{label}</option>)}
          <option value="">alle</option>
        </select>}>
        {!paper && <button className="secondary" onClick={() => setPaper(true)}>Papierantrag erfassen</button>}
        <ErrorBox error={error} />
        {items && shown.length === 0 && <p className="muted">Keine Anträge.</p>}
        {shown.length > 0 && <table>
          <thead><tr><th>Name</th><th>Status</th><th className="hide-sm">Eingelangt</th><th className="hide-sm">Kurs</th><th className="hide-sm">Betrag</th></tr></thead>
          <tbody>{shown.map(a => (
            <tr key={a.id} className="clickable" onClick={() => nav(`/antraege/${a.id}`)}>
              <td className="wrap"><Link to={`/antraege/${a.id}`} onClick={e => e.stopPropagation()}>{a.name}</Link>{a.callSign && <span className="muted"> {a.callSign}</span>}</td>
              <td className="wrap">
                <Badge tone={statusText[a.status]?.[1]}>{statusText[a.status]?.[0] ?? a.status}</Badge>
                {a.suggestedPayments > 0 && <> <Badge tone="ok">{a.suggestedPayments === 1 ? 'Zahlung gefunden' : `${a.suggestedPayments} mögliche Zahlungen`}</Badge></>}
              </td>
              <td className="hide-sm">{date(a.submittedAt)}</td>
              <td className="hide-sm">{a.courseName ?? '–'}</td>
              <td className="hide-sm">{a.total == null ? '–' : eur(a.total)}</td>
            </tr>
          ))}</tbody>
        </table>}
        <p className="muted">Anträge kommen über das <a className="tap" href="/antrag" target="_blank">Online-Formular</a> oder werden hier vom Papier übernommen.
          {formOpen != null && <> Das Online-Formular ist derzeit <strong>{formOpen ? 'offen' : 'geschlossen'}</strong>{!formOpen && <> (Einstellungen, Online-Antrag)</>}.</>}</p>
      </Card>
      {paper && <PaperForm onCancel={() => setPaper(false)} onSaved={id => { if (id) nav(`/antraege/${id}`); else { setPaper(false); reload() } }} />}
    </>
  )
}
