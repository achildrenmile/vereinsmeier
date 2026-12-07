import { useState } from 'react'
import { api, date } from '../api'
import { Badge, Card, ErrorBox, Field, useAction, useLoad } from '../ui'

type Resolution = { id: string; label: string; body: string; date: string; title: string; yes: number; no: number; abstain: number; outcome: string; castingVoteUsed: boolean }

export default function Resolutions() {
  const [list, error, reload] = useLoad(() => api.get<Resolution[]>('/api/resolutions'))
  const [f, setF] = useState({ title: '', text: '', yes: 0, no: 0, abstain: 0, chair: '' })
  const [run, actionError, busy] = useAction(() => { setF({ title: '', text: '', yes: 0, no: 0, abstain: 0, chair: '' }); reload() })
  const tie = f.yes === f.no && f.yes > 0

  return (
    <>
      <Card title="Beschluss erfassen (Umlaufbeschluss)">
        <p className="muted">Beschlüsse in Sitzungen bitte unter „Sitzungen“ erfassen (mit Anwesenheit). Das Datum ist immer heute.</p>
        <Field label="Titel"><input value={f.title} onChange={e => setF({ ...f, title: e.target.value })} /></Field>
        <Field label="Text"><textarea value={f.text} onChange={e => setF({ ...f, text: e.target.value })} /></Field>
        <div className="grid3">
          <Field label="Ja"><input type="number" min={0} value={f.yes} onChange={e => setF({ ...f, yes: +e.target.value })} /></Field>
          <Field label="Nein"><input type="number" min={0} value={f.no} onChange={e => setF({ ...f, no: +e.target.value })} /></Field>
          <Field label="Enthaltung"><input type="number" min={0} value={f.abstain} onChange={e => setF({ ...f, abstain: +e.target.value })} /></Field>
        </div>
        {tie && <Field label="Stimme des Präsidenten (Dirimierung)"><select value={f.chair} onChange={e => setF({ ...f, chair: e.target.value })}>
          <option value="">–</option><option value="yes">Ja</option><option value="no">Nein</option></select></Field>}
        <ErrorBox error={actionError} />
        <button disabled={busy || !f.title} onClick={() => run(() => api.post('/api/resolutions', {
          body: 'Praesidium', title: f.title, text: f.text, yes: f.yes, no: f.no, abstain: f.abstain,
          chairVotedYes: f.chair === '' ? null : f.chair === 'yes',
        }))}>Beschluss speichern</button>
      </Card>
      <Card title="Beschlussregister">
        <ErrorBox error={error} />
        <table>
          <thead><tr><th>Nr.</th><th>Datum</th><th>Titel</th><th>Stimmen</th><th>Ergebnis</th></tr></thead>
          <tbody>{(list ?? []).map(r => (
            <tr key={r.id}><td>{r.label}</td><td>{date(r.date)}</td><td>{r.title}</td>
              <td>{r.yes}/{r.no}/{r.abstain}{r.castingVoteUsed && ' (D)'}</td>
              <td><Badge tone={r.outcome === 'Adopted' ? 'ok' : 'bad'}>{r.outcome === 'Adopted' ? 'angenommen' : 'abgelehnt'}</Badge></td></tr>
          ))}</tbody>
        </table>
      </Card>
    </>
  )
}
