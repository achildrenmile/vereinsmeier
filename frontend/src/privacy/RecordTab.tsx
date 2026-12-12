import { useState } from 'react'
import { api, date, openFile } from '../api'
import { Badge, Card, ErrorBox, Field, useAction, useLoad } from '../ui'
import { dateTime, type Activity, type ProcessingRecord } from './model'
import { Area, Confirm, ResolutionSelect } from './shared'

const texts = [
  ['purpose', 'Zweck'], ['legalBasis', 'Rechtsgrundlage'], ['personCategories', 'Betroffene Personen'], ['dataCategories', 'Datenkategorien'],
  ['recipients', 'Empfänger'], ['thirdCountries', 'Drittländer'], ['erasureNote', 'Weitere Löschfristen'], ['securityMeasures', 'Sicherheitsmaßnahmen'],
] as const
type Form = Record<(typeof texts)[number][0] | 'title', string>
const empty: Form = { title: '', purpose: '', legalBasis: '', personCategories: '', dataCategories: '', recipients: '', thirdCountries: '', erasureNote: '', securityMeasures: '' }

/** Record of processing activities (UC-P-01). */
export default function RecordTab() {
  const [record, error, reload] = useLoad(() => api.get<ProcessingRecord>('/api/privacy/record'))
  const [adding, setAdding] = useState(false)
  const [resolution, setResolution] = useState('')
  const [run, actionError, busy] = useAction(reload)
  if (!record) return <ErrorBox error={error} />
  const last = record.versions[0]

  return (
    <>
      <Card title="Verarbeitungsverzeichnis">
        <p>Hier steht, welche Daten der Verein wofür verarbeitet (Art. 30 DSGVO). Die Vorlagen beschreiben diese App. Ergänze auch, was außerhalb der App geschieht, zum Beispiel Website, Newsletter oder Chatgruppen.</p>
        <p>{last ? <>Aktuell freigegeben: <strong>Version {last.number}</strong> vom {date(last.approvedOn)}. </> : 'Noch keine Version freigegeben. '}
          {record.changedSinceApproval && <Badge tone="warn">seit der Freigabe geändert</Badge>}</p>
        {record.missingTemplates.length > 0 && <div className="notice">
          <p>Vorlagen, die noch nicht im Verzeichnis sind: {record.missingTemplates.join(', ')}</p>
          <button disabled={busy} onClick={() => run(() => api.post('/api/privacy/record/templates'))}>Vorlagen übernehmen</button>
        </div>}
        {record.entries.map(a => <Entry key={a.id + a.updatedAt} a={a} onSaved={reload} />)}
        {adding ? <ActivityForm initial={empty} onCancel={() => setAdding(false)}
          onSave={async f => { await api.post('/api/privacy/record/entries', f); setAdding(false); reload() }} />
          : <button className="secondary" onClick={() => setAdding(true)}>Eintrag hinzufügen</button>}
        <ErrorBox error={actionError} />
      </Card>
      <Card title="Freigabe">
        {record.blockers.length > 0 ? <>
          <p>Vor der Freigabe ist noch zu tun:</p>
          <ul>{record.blockers.map(b => <li key={b}>{b}</li>)}</ul>
        </> : last && !record.changedSinceApproval ? <p className="ok">Das Verzeichnis ist unverändert freigegeben.</p> : <>
          <p>Die Freigabe speichert den jetzigen Stand mit heutigem Datum und deinem Namen als neue Version. Frühere Versionen bleiben lesbar.</p>
          <ResolutionSelect value={resolution} onChange={setResolution} />
          <button disabled={busy} onClick={() => run(() => api.post('/api/privacy/record/approve', { contentHash: record.contentHash, resolutionId: resolution || null }))}>Verzeichnis freigeben</button>
        </>}
      </Card>
      {record.versions.length > 0 && <Card title="Versionen">
        <table><thead><tr><th>Version</th><th>Freigabe</th><th></th></tr></thead><tbody>{record.versions.map(v => (
          <tr key={v.number}><td>{v.number}</td><td>{date(v.approvedOn)}, {v.approvedBy}{v.resolutionLabel && <> (Beschluss {v.resolutionLabel})</>}</td>
            <td><button className="link" onClick={() => run(() => openFile(`/api/privacy/record/versions/${v.number}/record.pdf`))}>PDF</button></td></tr>
        ))}</tbody></table>
      </Card>}
    </>
  )
}

function Entry({ a, onSaved }: { a: Activity; onSaved: () => void }) {
  const [editing, setEditing] = useState(false)
  const [run, error, busy] = useAction(onSaved)
  return (
    <details className="entry">
      <summary><strong>{a.title || 'ohne Bezeichnung'}</strong>
        {a.needsReview && <Badge tone="warn">prüfen</Badge>}
        {a.missing.length > 0 && <Badge tone="bad">unvollständig</Badge>}
      </summary>
      {a.needsReview && <div className="notice">
        <p>Die Löschfristen in den Einstellungen haben sich geändert. Passt der Eintrag noch?</p>
        <button disabled={busy} onClick={() => run(() => api.post(`/api/privacy/record/entries/${a.id}/reviewed`, { periods: a.periods }))}>Geprüft</button>
      </div>}
      {a.missing.length > 0 && <p>Zu ergänzen: {a.missing.join(', ')}</p>}
      {editing ? <>
        <ActivityForm initial={a} periods={a.periods} onCancel={() => setEditing(false)}
          onSave={async f => { await api.put(`/api/privacy/record/entries/${a.id}`, f); onSaved() }} />
      </> : <>
        <dl className="facts">
          {texts.filter(([k]) => k !== 'erasureNote').map(([k, label]) => <FactRow key={k} label={label} value={a[k]} />)}
          {a.processors.length > 0 && <FactRow label="Dienstleister" value={a.processors.join(', ')} />}
          <FactRow label="Löschfristen" value={[a.periods, a.erasureNote].filter(Boolean).join('\n')} />
        </dl>
        <p className="muted">Zuletzt geändert am {dateTime(a.updatedAt)} von {a.updatedBy}</p>
        <button className="secondary" onClick={() => setEditing(true)}>Bearbeiten</button>
        <Confirm label="Entfernen" yes="Ja, entfernen" disabled={busy} question="Den Eintrag aus dem Verzeichnis entfernen? In freigegebenen Versionen bleibt er erhalten."
          onYes={() => run(() => api.del(`/api/privacy/record/entries/${a.id}`))} />
      </>}
      <ErrorBox error={error} />
    </details>
  )
}

const FactRow = ({ label, value }: { label: string; value: string }) => <><dt>{label}</dt><dd>{value || '–'}</dd></>

function ActivityForm({ initial, periods, onSave, onCancel }: { initial: Form; periods?: string; onSave: (f: Form) => Promise<void>; onCancel: () => void }) {
  const [f, setF] = useState<Form>(() => Object.fromEntries(Object.keys(empty).map(k => [k, initial[k as keyof Form]])) as Form)
  const [run, error, busy] = useAction()
  return (
    <form onSubmit={e => { e.preventDefault(); run(() => onSave(f)) }}>
      <Field label="Bezeichnung"><input required value={f.title} onChange={e => setF({ ...f, title: e.target.value })} /></Field>
      {texts.map(([k, label]) => <div key={k}>
        {k === 'erasureNote' && periods && <><span className="muted">Löschfristen aus den Einstellungen</span><pre className="preview">{periods}</pre></>}
        <Area label={label} value={f[k]} onChange={v => setF({ ...f, [k]: v })} />
      </div>)}
      <ErrorBox error={error} />
      <button disabled={busy}>Speichern</button>
      <button type="button" className="secondary" onClick={onCancel}>Abbrechen</button>
    </form>
  )
}
