import { Link } from 'react-router-dom'
import { api, date } from '../api'
import { Badge, Card, ErrorBox, useLoad } from '../ui'

type Loan = { itemId: string; label: string; item: string; member: string; dueOn: string }
type Check = { itemId: string; label: string; item: string; dueOn: string; overdue: boolean; responsible: string | null; responsibleLeft: boolean }

/** Dashboard: loans that should be back and checks that are due soon (UC-I-02, UC-I-03). */
export default function InventoryAttention() {
  const [data, error] = useLoad(() => api.get<{ overdueLoans: Loan[]; checks: Check[] }>('/api/inventory/attention'))
  if (error) return <ErrorBox error={error} />
  if (!data || data.overdueLoans.length + data.checks.length === 0) return null
  return (
    <Card title="Inventar">
      {data.overdueLoans.length > 0 && <>
        <h3>Überfällige Ausleihen</h3>
        <ul className="plain">{data.overdueLoans.map(l => <li key={l.itemId} className="choice">
          <div>{l.item} <span className="muted">{l.label}</span>: {l.member} <Badge tone="bad">Rückgabe war am {date(l.dueOn)}</Badge></div>
          <Link className="tap" to={`/inventar/${l.itemId}`}>Öffnen</Link></li>)}</ul>
      </>}
      {data.checks.length > 0 && <>
        <h3>Fällige Prüfungen</h3>
        <ul className="plain">{data.checks.map(c => <li key={c.itemId} className="choice">
          <div>{c.item} <span className="muted">{c.label}, {c.responsible ? `verantwortlich: ${c.responsible}${c.responsibleLeft ? ' (ausgetreten, bitte neu zuweisen)' : ''}` : 'niemand verantwortlich'}</span>{' '}
            <Badge tone={c.overdue ? 'bad' : 'warn'}>{c.overdue ? 'fällig seit' : 'fällig am'} {date(c.dueOn)}</Badge></div>
          <Link className="tap" to={`/inventar/${c.itemId}`}>Öffnen</Link></li>)}</ul>
      </>}
    </Card>
  )
}
