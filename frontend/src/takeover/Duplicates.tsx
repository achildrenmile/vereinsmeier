import { api } from '../api'
import { Badge, Card, ErrorBox, useAction, useLoad } from '../ui'
import { base, type Duplicates as Data, type Side, type Suggestion } from './model'

/** UC-T-02: possible duplicates. The app suggests, a person decides. */
export default function Duplicates({ onChange }: { onChange: () => void }) {
  const [data, error, reload] = useLoad(() => api.get<Data>(`${base}/duplicates`))
  const changed = () => { reload(); onChange() }
  const strong = data?.suggestions.filter(s => s.strength === 'Strong') ?? []
  const weak = data?.suggestions.filter(s => s.strength === 'Weak') ?? []
  return (
    <>
      <Card title="Mögliche Dubletten">
        <p className="muted">Die App schlägt nur vor. Zusammengeführt wird erst, wenn du es bestätigst. Bis zur Übernahme kannst du alles rückgängig machen.</p>
        <ErrorBox error={error} />
        {data && data.suggestions.length === 0 && <p>Keine offenen Vorschläge.</p>}
      </Card>
      {strong.length > 0 && <h2 className="section">Deutliche Übereinstimmung ({strong.length})</h2>}
      {strong.map(s => <Pair key={s.left.id + s.right.id} s={s} onDone={changed} />)}
      {weak.length > 0 && <h2 className="section">Nur ähnlich ({weak.length})</h2>}
      {weak.map(s => <Pair key={s.left.id + s.right.id} s={s} onDone={changed} />)}
      {data && data.rejected.length > 0 && <Rejected rejected={data.rejected} onDone={changed} />}
    </>
  )
}

const where = { Row: '', Member: 'Mitglied in der App', Application: 'Antrag in der App' }

const SideView = ({ side }: { side: Side }) => (
  <div className="side">
    <strong>{side.name}</strong>
    <div className="muted">{[where[side.target], ...side.sources].filter(Boolean).join(', ')}</div>
    <dl className="facts">{side.values.map((v, i) => <div key={i} className="pair"><dt>{v.label}</dt><dd>{v.value}</dd></div>)}</dl>
  </div>
)

function Pair({ s, onDone }: { s: Suggestion; onDone: () => void }) {
  const [run, error, busy] = useAction(onDone)
  const pair = { personId: s.left.id, target: s.right.target, targetId: s.right.id }
  const yes = { Row: 'Dieselbe Person, zusammenführen', Member: 'Das ist dieses Mitglied, verknüpfen', Application: 'Das ist dieser Antrag, verknüpfen' }[s.right.target]
  return (
    <Card>
      <p className="badges">{s.reasons.map(r => <Badge key={r} tone={s.strength === 'Strong' ? 'warn' : 'neutral'}>{r}</Badge>)}</p>
      {s.family && <p>Name oder Geburtsdatum sind verschieden. Vielleicht teilt sich eine Familie die Kontaktdaten.</p>}
      <div className="grid2"><SideView side={s.left} /><SideView side={s.right} /></div>
      <div className="row">
        <button disabled={busy} onClick={() => run(() => api.post(`${base}/duplicates/confirm`, pair))}>{yes}</button>
        <button className="secondary" disabled={busy} onClick={() => run(() => api.post(`${base}/duplicates/reject`, pair))}>Verschiedene Personen</button>
      </div>
      <ErrorBox error={error} />
    </Card>
  )
}

function Rejected({ rejected, onDone }: { rejected: Data['rejected']; onDone: () => void }) {
  const [run, error, busy] = useAction(onDone)
  return (
    <Card title="Als verschieden entschieden">
      {rejected.map(r => (
        <div key={r.personId + r.targetId} className="choice">
          <div>{r.personName} und {r.targetName}{r.target !== 'Row' && <span className="muted"> ({where[r.target]})</span>}</div>
          <button className="link" disabled={busy} onClick={() => run(() => api.post(`${base}/duplicates/reopen`, { personId: r.personId, target: r.target, targetId: r.targetId }))}>Wieder vorschlagen</button>
        </div>
      ))}
      <ErrorBox error={error} />
    </Card>
  )
}
