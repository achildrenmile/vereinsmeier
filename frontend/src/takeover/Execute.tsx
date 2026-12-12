import { useState } from 'react'
import { api, date } from '../api'
import { Badge, Card, ErrorBox, Field, useAction, useLoad } from '../ui'
import { typeLabel } from '../memberTypes'
import { base, type Overview, type Preview } from './model'

type Resolution = { id: string; label: string; title: string; outcome: string; body: string; date: string }

const people = (n: number) => `${n} ${n === 1 ? 'Person' : 'Personen'}`

/** UC-T-04: preview, then the takeover in one step. */
export default function Execute({ overview, onChange }: { overview: Overview; onChange: () => void }) {
  const [resolutions] = useLoad(() => api.get<Resolution[]>('/api/resolutions'))
  const [resolutionId, setResolutionId] = useState('')
  const [preview, error, reload] = useLoad(() => api.post<Preview>(`${base}/preview`, { resolutionId: resolutionId || null }), [resolutionId])
  const [excluded, setExcluded] = useState<string[]>([])
  const [final, setFinal] = useState<Preview | null>(null)
  const [result, setResult] = useState<string | null>(null)
  const [run, actionError, busy] = useAction()

  const start = overview.sources.map(s => new Date(s.createdAt).toLocaleDateString('sv-SE')).sort()[0] ?? ''
  const usable = (resolutions ?? []).filter(r => r.outcome === 'Adopted' && r.date >= start)
  const ready = (preview?.items ?? []).filter(i => i.problems.length === 0)
  const blocked = (preview?.items ?? []).filter(i => i.problems.length > 0)
  const chosen = ready.filter(i => !excluded.includes(i.personId))
  const body = { personIds: chosen.map(i => i.personId), resolutionId: resolutionId || null }

  if (result) return <Card title="Übernommen"><p role="status" className="ok">{result}</p>
    <p>Die neuen Mitglieder findest du unter „Übernommen“. Dort kannst du sie einzeln zum Login einladen.</p>
    <button className="secondary" onClick={() => { setResult(null); setFinal(null); reload() }}>Weiter</button></Card>

  if (final) {
    const create = final.items.filter(i => i.action === 'Create').length
    const problems = final.items.filter(i => i.problems.length > 0)
    return (
      <Card title="Übernahme bestätigen">
        <ul>
          {create > 0 && <li>{create} {create === 1 ? 'neues Mitglied wird' : 'neue Mitglieder werden'} angelegt.</li>}
          {final.items.length - create > 0 && <li>{final.items.length - create} {final.items.length - create === 1 ? 'bestehendes Mitglied wird' : 'bestehende Mitglieder werden'} ergänzt.</li>}
          <li>Es werden keine Beiträge vorgeschrieben und keine E-Mails verschickt.</li>
          {final.notMembers > 0 && <li>Die Daten von {final.notMembers} {final.notMembers === 1 ? 'Person' : 'Personen'} mit „kein Mitglied“ werden gelöscht.</li>}
          {final.deletesEverything && <li>Danach ist niemand mehr offen. Alle Quellen und Zwischendaten werden gelöscht.</li>}
        </ul>
        {problems.map(i => <p key={i.personId} className="error">{i.name}: {i.problems.join(' ')}</p>)}
        <p>Die Übernahme kann nicht rückgängig gemacht werden.</p>
        <div className="row">
          <button disabled={busy || problems.length > 0} onClick={() => run(async () => {
            const r = await api.post<{ created: number; updated: number; deleted: number; deletedEverything: boolean }>(`${base}/execute`, { ...body, stamp: final.stamp })
            setResult(`Neu angelegt: ${r.created}, ergänzt: ${r.updated}.${r.deletedEverything ? ' Alle Zwischendaten sind gelöscht.' : ''}`); onChange()
          })}>{busy ? 'Wird übernommen …' : `${people(final.items.length)} übernehmen`}</button>
          <button className="link" disabled={busy} onClick={() => { setFinal(null); reload() }}>Zurück</button>
        </div>
        <ErrorBox error={actionError} />
      </Card>
    )
  }

  return (
    <>
      <Card title="Übernehmen">
        <p>Hier stehen alle Personen, die als „Mitglied“ entschieden sind. Erst mit der Übernahme werden sie echte Mitglieder.</p>
        <div className="notice"><p><strong>Beiträge:</strong> Bei der Übernahme wird nichts vorgeschrieben. Der nächste Beitragslauf erfasst die neuen Mitglieder aber wie alle anderen. Was er bei jeder Person macht, steht unten dabei.</p></div>
        <Field label="Beschluss, der die Liste bestätigt (freiwillig)"><select value={resolutionId} onChange={e => setResolutionId(e.target.value)}>
          <option value="">kein Beschluss</option>{usable.map(r => <option key={r.id} value={r.id}>{r.label} vom {date(r.date)}: {r.title}</option>)}</select></Field>
        <p className="muted">Wählbar sind angenommene Beschlüsse seit dem {date(start)}. Für ordentliche Mitglieder und Ehrenmitglieder ist ein Beschluss nötig. Der Beschluss behält sein Datum, die Übernahme bekommt das heutige.</p>
        <ErrorBox error={error ?? actionError} />
        {preview && preview.items.length === 0 && <p>Noch niemand ist als Mitglied entschieden.</p>}
        {preview && preview.items.length === 0 && preview.notMembers > 0 && <p className="muted">Personen mit „kein Mitglied“ werden mit der nächsten Übernahme oder am Ende der Frist gelöscht. Früher geht es mit „Arbeitsbereich löschen“ unter „Quellen“.</p>}
      </Card>
      {blocked.length > 0 && <Card title={`Noch nicht möglich (${blocked.length})`}>
        {blocked.map(i => <div key={i.personId} className="choice"><div><strong>{i.name}</strong><ul>{i.problems.map(p => <li key={p}>{p}</li>)}</ul></div></div>)}
      </Card>}
      {ready.length > 0 && <Card title={`Bereit (${ready.length})`}>
        {ready.map(i => (
          <div key={i.personId} className="choice">
            <div>
              <label className="check"><input type="checkbox" checked={!excluded.includes(i.personId)} onChange={e => setExcluded(e.target.checked ? excluded.filter(x => x !== i.personId) : [...excluded, i.personId])} />
                <strong>{i.name}</strong> <Badge tone={i.action === 'Create' ? 'ok' : 'neutral'}>{i.action === 'Create' ? 'neu' : `ergänzt Nr. ${i.memberNumber}`}</Badge></label>
              <div>{typeLabel(i.memberType ?? '')}, Eintritt {i.entryDate}{i.household && `, Haushalt von ${i.household}`}</div>
              <div>{i.fee}</div>
              {i.hints.map(h => <div key={h} className="muted">{h}</div>)}
              {i.changes.length > 0 ? <details><summary>{i.action === 'Create' ? 'Daten' : `${i.changes.length} Änderungen`}</summary>
                <dl className="facts">{i.changes.map(c => <div key={c.label} className="pair"><dt>{c.label}</dt><dd>{i.action === 'Update' && `${c.from ?? 'leer'} → `}{c.to}</dd></div>)}</dl></details>
                : i.action === 'Update' && <div className="muted">Keine Änderungen.</div>}
            </div>
          </div>
        ))}
        <button disabled={busy || chosen.length === 0} onClick={() => run(async () => setFinal(await api.post<Preview>(`${base}/preview`, body)))}>Weiter mit {people(chosen.length)}</button>
      </Card>}
    </>
  )
}
