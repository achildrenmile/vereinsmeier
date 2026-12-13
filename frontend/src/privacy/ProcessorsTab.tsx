import { useState } from 'react'
import { api, date, openFile, today } from '../api'
import { Badge, Card, ErrorBox, Field, useAction, useLoad } from '../ui'
import type { ProcessingRecord, Processor, ServiceState } from './model'
import { Area, Confirm } from './shared'

const empty = {
  name: '', kind: 'Processor' as Processor['kind'], serviceKey: null as string | null, purpose: '', dataCategories: '', place: '', thirdCountry: null as boolean | null,
  safeguards: '', agreementDate: null as string | null, agreementUrl: null as string | null, activityIds: [] as string[], endedOn: null as string | null,
}
type Form = typeof empty

/** Processors and recipients, and the release of optional services (UC-P-02). */
export default function ProcessorsTab() {
  const [list, error, reload] = useLoad(() => api.get<Processor[]>('/api/privacy/processors'))
  const [services, , reloadServices] = useLoad(() => api.get<ServiceState[]>('/api/privacy/services'))
  const [adding, setAdding] = useState<Form | null>(null)
  const changed = () => { reload(); reloadServices() }
  return (
    <>
      <Card title="Optionale externe Dienste">
        <p>Diese Dienste bleiben aus, bis der Eintrag vollständig ist und ein Präsidiumsmitglied sie freigegeben hat.</p>
        {services?.map(s => <div key={s.key} className="choice">
          <div><strong>{s.name}</strong> <Badge tone={s.allowed ? 'ok' : 'neutral'}>{s.allowed ? 'freigegeben' : 'aus'}</Badge>
            {s.missing.length > 0 && <div className="muted">Es fehlt: {s.missing.join(', ')}</div>}
            {s.template && <details><summary>Vorlage: Empfänger, Drittland, Aufbewahrung</summary>
              <p><strong>Empfänger:</strong> {s.template.recipient}</p><p><strong>Drittland:</strong> {s.template.safeguards}</p>
              <p><strong>Aufbewahrung beim Anbieter:</strong> {s.template.retention}</p><p className="muted">Quellen: {s.template.sources}</p>
              <p className="muted">Alles mit „[bitte prüfen“ muss der Verein selbst klären. Die App gibt keine Rechtsauskunft. Den Vertrag mit dem Anbieter und die Antwort auf die Frage nach dem Drittland trägst du selbst ein.</p></details>}</div>
          {!list?.some(p => p.serviceKey === s.key) && <button className="secondary" onClick={() => setAdding(s.template ? { ...empty, serviceKey: s.key, name: s.template.name, purpose: s.template.purpose, dataCategories: s.template.dataCategories, place: s.template.place, thirdCountry: s.template.thirdCountry, safeguards: s.template.safeguards } : { ...empty, serviceKey: s.key, purpose: s.name })}>{s.template ? 'Eintrag aus Vorlage anlegen' : 'Eintrag anlegen'}</button>}
        </div>)}
      </Card>
      <Card title="Dienstleister und Empfänger">
        <p>Alle Stellen außerhalb des Vereins, die Daten bekommen, zum Beispiel Hosting, E-Mail-Versand oder Verband.</p>
        <ErrorBox error={error} />
        {list?.length === 0 && <p className="muted">Noch keine Einträge.</p>}
        {list?.map(p => <Entry key={p.id} p={p} services={services ?? []} onSaved={changed} />)}
        {adding ? <ProcessorForm key={adding.serviceKey} initial={adding} services={services ?? []} onCancel={() => setAdding(null)}
          onSave={async f => { await api.post('/api/privacy/processors', f); setAdding(null); changed() }} />
          : <button className="secondary" onClick={() => setAdding(empty)}>Eintrag hinzufügen</button>}
      </Card>
    </>
  )
}

function Entry({ p, services, onSaved }: { p: Processor; services: ServiceState[]; onSaved: () => void }) {
  const [editing, setEditing] = useState(false)
  const [run, error, busy] = useAction(onSaved)
  const url = `/api/privacy/processors/${p.id}`
  const upload = (file: File | undefined) => file && run(() => { const d = new FormData(); d.append('file', file); return api.post(`${url}/agreement`, d) })
  return (
    <details className="entry">
      <summary><strong>{p.name}</strong>
        {p.missing.length > 0 ? <Badge tone="bad">unvollständig</Badge> : <Badge tone="ok">vollständig</Badge>}
        {p.serviceKey && <Badge tone={p.releasedAt ? 'ok' : 'neutral'}>{p.releasedAt ? 'freigegeben' : 'nicht freigegeben'}</Badge>}
        {p.endedOn && <Badge>beendet</Badge>}
      </summary>
      {p.missing.length > 0 && <p>Es fehlt: {p.missing.join(', ')}</p>}
      {editing ? <ProcessorForm initial={p} services={services} onCancel={() => setEditing(false)}
        onSave={async f => { await api.put(url, f); setEditing(false); onSaved() }} /> : <>
        <dl className="facts">
          <dt>Art</dt><dd>{p.kind === 'Processor' ? 'Auftragsverarbeiter' : 'Eigener Verantwortlicher (Empfänger)'}</dd>
          <dt>Zweck</dt><dd>{p.purpose || '–'}</dd>
          <dt>Datenkategorien</dt><dd>{p.dataCategories || '–'}</dd>
          <dt>Ort der Verarbeitung</dt><dd>{p.place || '–'}</dd>
          <dt>Drittland</dt><dd>{p.thirdCountry == null ? 'nicht angegeben' : p.thirdCountry ? `ja. ${p.safeguards}` : 'nein'}</dd>
          {p.kind === 'Processor' && <><dt>Vertrag</dt><dd>{p.agreementDate ? `vom ${date(p.agreementDate)} ` : 'ohne Datum '}
            {p.agreementUrl && <a href={p.agreementUrl} target="_blank" rel="noopener noreferrer">Link öffnen</a>}
            {p.hasAgreementFile && <button className="link" onClick={() => run(() => openFile(`${url}/agreement`))}>Datei öffnen</button>}</dd></>}
          {p.releasedAt && <><dt>Freigabe</dt><dd>{date(p.releasedAt)}, {p.releasedBy}</dd></>}
        </dl>
        {p.kind === 'Processor' && <Field label={p.hasAgreementFile ? 'Vertrag ersetzen (PDF, JPEG oder PNG, höchstens 10 MB)' : 'Vertrag hochladen (PDF, JPEG oder PNG, höchstens 10 MB)'}>
          <input type="file" accept="application/pdf,image/jpeg,image/png" disabled={busy} onChange={e => { upload(e.target.files?.[0]); e.target.value = '' }} /></Field>}
        {p.serviceKey && !p.releasedAt && <button disabled={busy || p.missing.length > 0} onClick={() => run(() => api.post(`${url}/release`, { updatedAt: p.updatedAt }))}>Dienst freigeben</button>}
        {p.releasedAt && <button className="secondary" disabled={busy} onClick={() => run(() => api.post(`${url}/withdraw-release`))}>Freigabe zurückziehen</button>}
        <button className="secondary" onClick={() => setEditing(true)}>Bearbeiten</button>
        {!p.releasedAt && <Confirm label="Löschen" yes="Ja, löschen" disabled={busy} question="Diesen Eintrag samt Vertragsdatei löschen?" onYes={() => run(() => api.del(url))} />}
      </>}
      <ErrorBox error={error} />
    </details>
  )
}

function ProcessorForm({ initial, services, onSave, onCancel }: { initial: Form; services: ServiceState[]; onSave: (f: Form) => Promise<void>; onCancel: () => void }) {
  const [f, setF] = useState<Form>(() => Object.fromEntries(Object.keys(empty).map(k => [k, initial[k as keyof Form]])) as Form)
  const [record] = useLoad(() => api.get<ProcessingRecord>('/api/privacy/record'))
  const [run, error, busy] = useAction()
  const set = (patch: Partial<Form>) => setF({ ...f, ...patch })
  return (
    <form className="panel" onSubmit={e => { e.preventDefault(); run(() => onSave(f)) }}>
      {f.serviceKey && <p className="muted">Jede Änderung zieht eine bestehende Freigabe zurück.</p>}
      <div className="grid2">
        <Field label="Name"><input required value={f.name} onChange={e => set({ name: e.target.value })} /></Field>
        <Field label="Art"><select value={f.kind} onChange={e => set({ kind: e.target.value as Form['kind'] })}>
          <option value="Processor">Auftragsverarbeiter</option><option value="Recipient">Eigener Verantwortlicher (Empfänger)</option></select></Field>
        <Field label="Optionaler Dienst dieser App"><select value={f.serviceKey ?? ''} onChange={e => set({ serviceKey: e.target.value || null })}>
          <option value="">keiner</option>{services.map(s => <option key={s.key} value={s.key}>{s.name}</option>)}</select></Field>
        <Field label="Ort der Verarbeitung (Land)"><input value={f.place} onChange={e => set({ place: e.target.value })} /></Field>
      </div>
      <Area label="Zweck" value={f.purpose} onChange={purpose => set({ purpose })} />
      <Area label="Datenkategorien" value={f.dataCategories} onChange={dataCategories => set({ dataCategories })} />
      <Field label="Gehen Daten in ein Land außerhalb des EWR?"><select value={f.thirdCountry == null ? '' : String(f.thirdCountry)}
        onChange={e => set({ thirdCountry: e.target.value === '' ? null : e.target.value === 'true' })}>
        <option value="">bitte wählen</option><option value="false">nein</option><option value="true">ja</option></select></Field>
      {f.thirdCountry && <Area label="Garantien für das Drittland" hint="Zum Beispiel Angemessenheitsbeschluss oder Standardvertragsklauseln." value={f.safeguards} onChange={safeguards => set({ safeguards })} />}
      {f.kind === 'Processor' && <div className="grid2">
        <Field label="Datum des Auftragsverarbeitungsvertrags"><input type="date" max={today()} value={f.agreementDate ?? ''} onChange={e => set({ agreementDate: e.target.value || null })} /></Field>
        <Field label="Link zum Vertrag (oder Datei nach dem Speichern hochladen)"><input type="url" placeholder="https://" value={f.agreementUrl ?? ''} onChange={e => set({ agreementUrl: e.target.value || null })} /></Field>
      </div>}
      <fieldset className="plain"><legend className="muted">Betrifft diese Einträge im Verzeichnis</legend>
        {record?.entries.length === 0 && <p>Leg zuerst Einträge im Verzeichnis an.</p>}
        <div className="checks">{record?.entries.map(a => <label key={a.id} className="check"><input type="checkbox" checked={f.activityIds.includes(a.id)}
          onChange={e => set({ activityIds: e.target.checked ? [...f.activityIds, a.id] : f.activityIds.filter(x => x !== a.id) })} />{a.title}</label>)}</div>
      </fieldset>
      <Field label="Beendet am (leer, solange der Dienst verwendet wird)"><input type="date" max={today()} value={f.endedOn ?? ''} onChange={e => set({ endedOn: e.target.value || null })} /></Field>
      <ErrorBox error={error} />
      <button disabled={busy}>Speichern</button>
      <button type="button" className="secondary" onClick={onCancel}>Abbrechen</button>
    </form>
  )
}
