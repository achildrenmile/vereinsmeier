import { Link } from 'react-router-dom'
import { api } from '../api'
import { Card, Field, useLoad } from '../ui'
import { roleName, type OfficeFunction, type OfficeSettings } from './model'

/** Dashboard: what is open around functions and reports. */
export function OfficeWarnings() {
  const [w] = useLoad(() => api.get<{ offices: string[]; reports: string[] }>('/api/offices/warnings'))
  return (
    <>
      {w != null && w.reports.length > 0 && <Card title="Vereinsbehörde" actions={<Link className="tap" to="/funktionen/meldungen">Zu den Meldungen</Link>}>
        {w.reports.map(x => <p key={x} className="warning">{x}</p>)}
      </Card>}
      {w != null && w.offices.length > 0 && <Card title="Funktionen im Präsidium" actions={<Link className="tap" to="/funktionen">Zu den Funktionen</Link>}>
        {w.offices.map(x => <p key={x} className="warning">{x}</p>)}
      </Card>}
    </>
  )
}

/** Every member sees who holds a function today, names only. */
export function CurrentOffices() {
  const [list] = useLoad(() => api.get<{ function: string; name: string }[]>('/api/offices/current'))
  if (!list?.length) return null
  return (
    <Card title="Präsidium">
      <dl className="facts">{list.map(o => <div key={o.function + o.name} style={{ display: 'contents' }}><dt>{o.function}</dt><dd>{o.name}</dd></div>)}</dl>
    </Card>
  )
}

/** New general assembly: items the app suggests for the agenda; a person takes them over. */
export function AgendaSuggestions({ on, agenda, onAdd }: { on: string; agenda: string; onAdd: (line: string) => void }) {
  const [list] = useLoad(() => api.get<{ text: string; reason: string }[]>(`/api/offices/agenda-suggestions${/^\d{4}-\d{2}-\d{2}$/.test(on) ? `?on=${on}` : ''}`), [on])
  const lines = agenda.split('\n').map(l => l.trim())
  const open = (list ?? []).filter(s => !lines.includes(s.text))
  if (open.length === 0) return null
  return (
    <div className="notice">
      <p>Vorschläge für die Tagesordnung:</p>
      {open.map(s => <div key={s.text} className="choice">
        <div>{s.text}<br /><span className="muted">{s.reason}</span></div>
        <button type="button" className="secondary" onClick={() => onAdd(s.text)}>Übernehmen</button>
      </div>)}
    </div>
  )
}

const roleNames: [string, string][] = [['', 'keine'], ...['praesident', 'vizepraesident', 'kassier'].map((k): [string, string] => [k, roleName(k)])]

export function OfficeSettingsCard({ value: o, onChange }: { value: OfficeSettings; onChange: (o: OfficeSettings) => void }) {
  const setFunction = (i: number, patch: Partial<OfficeFunction>) => onChange({ ...o, functions: o.functions.map((f, n) => (n === i ? { ...f, ...patch } : f)) })
  return (
    <Card title="Präsidium und Vereinsbehörde" actions={<button className="secondary" onClick={() => onChange({ ...o, functions: [...o.functions, { name: '', seats: 1, role: null }] })}>Funktion hinzufügen</button>}>
      {o.functions.map((f, i) => (
        <fieldset key={i} className="card">
          <div className="grid3">
            <Field label="Funktion laut Statuten"><input maxLength={100} value={f.name} onChange={e => setFunction(i, { name: e.target.value })} /></Field>
            <Field label="Personen gleichzeitig"><input type="number" min="1" max="20" value={f.seats} onChange={e => setFunction(i, { seats: +e.target.value })} /></Field>
            <Field label="Rolle im Zugang (Vorschlag)"><select value={f.role ?? ''} onChange={e => setFunction(i, { role: e.target.value || null })}>
              {roleNames.map(([k, label]) => <option key={k} value={k}>{label}</option>)}</select></Field>
          </div>
          <button className="link" onClick={() => onChange({ ...o, functions: o.functions.filter((_, n) => n !== i) })}>Funktion entfernen</button>
        </fieldset>
      ))}
      <div className="grid2">
        <Field label="Funktionsperiode des Präsidiums (Jahre)"><input type="number" min="1" max="20" value={o.termYears} onChange={e => onChange({ ...o, termYears: +e.target.value })} /></Field>
        <Field label="Erinnerung vor Ablauf und vor der Generalversammlung (Tage)"><input type="number" min="1" max="365" value={o.reminderDays} onChange={e => onChange({ ...o, reminderDays: +e.target.value })} /></Field>
        <Field label="Geburtsort und Anschrift offener Meldungen löschen nach (Monaten)"><input type="number" min="1" max="24" value={o.reportDetailMonths} onChange={e => onChange({ ...o, reportDetailMonths: +e.target.value })} /></Field>
        <Field label="Generalversammlung mindestens alle (Jahre)"><input type="number" min="1" max="5" value={o.assemblyYears} onChange={e => onChange({ ...o, assemblyYears: +e.target.value })} /></Field>
        <Field label="ZVR-Zahl"><input inputMode="numeric" maxLength={12} value={o.registerNumber ?? ''} onChange={e => onChange({ ...o, registerNumber: e.target.value || null })} /></Field>
      </div>
      <label className="check"><input type="checkbox" checked={o.resignationNeedsSuccessor} onChange={e => onChange({ ...o, resignationNeedsSuccessor: e.target.checked })} />Ein Rücktritt wird laut Statuten erst mit der Nachfolge wirksam</label>
      <p className="muted">Fest vorgegeben durch das Vereinsgesetz: mindestens zwei Personen im Leitungsorgan (§ 5 Abs. 3), eine Generalversammlung mindestens alle fünf Jahre (§ 5 Abs. 2) und vier Wochen für Meldungen (§ 14).</p>
    </Card>
  )
}

/** Resolution of the general assembly: marks a change of the statutes, which has to be reported. */
export const StatutesFlag = ({ checked, onChange }: { checked: boolean; onChange: (v: boolean) => void }) => (
  <>
    <label className="check"><input type="checkbox" checked={checked} onChange={e => onChange(e.target.checked)} />Dieser Beschluss ändert die Statuten</label>
    {checked && <p className="warning">Wird er angenommen, entsteht eine offene Meldung an die Vereinsbehörde. Der Verein darf auf Grundlage der geänderten Statuten erst tätig werden, wenn die Behörde das erlaubt hat oder die gesetzliche Wartefrist abgelaufen ist.</p>}
  </>
)
