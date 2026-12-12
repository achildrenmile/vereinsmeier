import { useState } from 'react'
import { api, date, today } from '../api'
import { Card, ErrorBox, Field, useAction, useLoad } from '../ui'
import { endReasons, type EndReason, type OfficeOverview } from './model'
import { AdoptedResolution } from './shared'

type Member = { id: string; firstName: string; lastName: string; number: number | null; status: string }
type Check = { errors: string[]; warnings: string[] }

const addYears = (d: string, years: number) => (d ? `${+d.slice(0, 4) + years}${d.slice(4).replace('-02-29', '-02-28')}` : '')

/** Entry in two steps: the server checks, a person confirms any warning. */
export default function NewTerm({ overview, initial, onClose, onSaved }: {
  overview: OfficeOverview; initial: { memberId: string; function: string }; onClose: () => void; onSaved: () => void
}) {
  const [members, memberError] = useLoad(() => api.get<Member[]>('/api/members'))
  const period = (start: string) => ({ startsOn: start, plannedEnd: addYears(start, overview.termYears) })
  const [f, setF] = useState({
    ...initial, appointment: 'Elected', recordedLater: initial.memberId !== '', resolutionId: '', appointedOn: '', ...period(today()),
    over: false, endedOn: '', endReason: 'EndOfTerm' as EndReason, confirmedOn: '', reportNeeded: false,
  })
  const [keep, setKeep] = useState<string[]>([])
  const [check, setCheck] = useState<Check | null>(null)
  const [accepted, setAccepted] = useState(false)
  const [run, error, busy] = useAction()
  const set = (patch: Partial<typeof f>) => { setF({ ...f, ...patch }); setCheck(null); setAccepted(false) }
  const over = f.recordedLater && f.over
  const seats = overview.functions.find(x => x.name === f.function)?.seats ?? 1
  const running = over ? [] : overview.terms.filter(t => t.function === f.function && t.endedOn == null && t.startsOn < f.startsOn)
  // With one seat the old term has to end; with several a person chooses.
  const ends = running.filter(t => seats === 1 || t.memberId === f.memberId ? !keep.includes(t.id) : keep.includes(t.id)).map(t => t.id)
  const input = {
    memberId: f.memberId, function: f.function, appointment: f.appointment, recordedLater: f.recordedLater, resolutionId: f.recordedLater ? null : f.resolutionId || null,
    appointedOn: f.recordedLater ? f.appointedOn || null : null, startsOn: f.startsOn, plannedEnd: f.plannedEnd, endsTermIds: ends,
    endedOn: over ? f.endedOn || null : null, endReason: over ? f.endReason : null,
    confirmedOn: f.recordedLater && f.appointment === 'Coopted' ? f.confirmedOn || null : null, reportNeeded: f.recordedLater && !over && f.reportNeeded,
  }
  const complete = f.memberId && f.function && (f.recordedLater ? f.appointedOn : f.resolutionId) && f.startsOn && f.plannedEnd && (!over || f.endedOn)
  const people = (members ?? []).filter(m => m.status === 'Active' || (over && m.status === 'Left'))

  return (
    <Card title="Funktionsperiode erfassen" actions={<button className="link" onClick={onClose}>Schließen</button>}>
      <p className="muted">Auch eine Wiederwahl ist eine neue Funktionsperiode; die alte bleibt erhalten.</p>
      <div className="grid2">
        <Field label="Funktion"><select value={f.function} onChange={e => set({ function: e.target.value })}>
          <option value="">bitte wählen</option>{overview.functions.map(x => <option key={x.name}>{x.name}</option>)}</select></Field>
        <Field label="Mitglied"><select value={f.memberId} onChange={e => set({ memberId: e.target.value })}>
          <option value="">bitte wählen</option>{people.map(m => <option key={m.id} value={m.id}>{m.number} {m.firstName} {m.lastName}{m.status === 'Left' ? ' (ausgetreten)' : ''}</option>)}</select></Field>
        <Field label="Bestellung"><select value={f.appointment} onChange={e => set({ appointment: e.target.value, resolutionId: '' })}>
          <option value="Elected">Wahl durch die Generalversammlung</option><option value="Coopted">Kooptierung durch das Präsidium</option></select></Field>
        {f.recordedLater
          ? <Field label="Tatsächliches Datum der Bestellung"><input type="date" max={today()} value={f.appointedOn} onChange={e => set({ appointedOn: e.target.value, ...(e.target.value && period(e.target.value)) })} /></Field>
          : <div><AdoptedResolution body={f.appointment === 'Elected' ? 'GeneralAssembly' : 'Praesidium'} value={f.resolutionId} onChange={(id, r) => set({ resolutionId: id, ...(r && period(r.date)) })} /></div>}
      </div>
      <label className="check"><input type="checkbox" checked={f.recordedLater} onChange={e => set({ recordedLater: e.target.checked })} />Ohne Beschluss aus dem Register erfassen, z. B. weil die Bestellung älter ist (wird als „nachgetragen“ gekennzeichnet)</label>
      {f.recordedLater && <label className="check"><input type="checkbox" checked={f.over} onChange={e => set({ over: e.target.checked })} />Die Funktionsperiode ist schon beendet (Vereinsgeschichte)</label>}
      <div className="grid2">
        <Field label="Beginn"><input type="date" value={f.startsOn} onChange={e => set({ startsOn: e.target.value })} /></Field>
        <Field label="Geplantes Ende"><input type="date" value={f.plannedEnd} onChange={e => set({ plannedEnd: e.target.value })} /></Field>
        {over && <>
          <Field label="Erster Tag ohne Funktion"><input type="date" max={today()} value={f.endedOn} onChange={e => set({ endedOn: e.target.value })} /></Field>
          <Field label="Grund"><select value={f.endReason} onChange={e => set({ endReason: e.target.value as EndReason })}>
            {(Object.keys(endReasons) as EndReason[]).map(r => <option key={r} value={r}>{endReasons[r]}</option>)}</select></Field>
        </>}
        {f.recordedLater && f.appointment === 'Coopted' && <Field label="Von der Generalversammlung bestätigt am (leer = offen)"><input type="date" max={today()} value={f.confirmedOn} onChange={e => set({ confirmedOn: e.target.value })} /></Field>}
      </div>
      {running.map(t => <label key={t.id} className="check"><input type="checkbox" checked={ends.includes(t.id)} onChange={() => { setKeep(keep.includes(t.id) ? keep.filter(x => x !== t.id) : [...keep, t.id]); setCheck(null); setAccepted(false) }} />
        Die bisherige Funktionsperiode von {t.name} endet mit dem Beginn der neuen{f.startsOn && ` (${date(f.startsOn)})`}</label>)}
      {f.recordedLater && !over && <label className="check"><input type="checkbox" checked={f.reportNeeded} onChange={e => set({ reportNeeded: e.target.checked })} />Die Bestellung wurde der Vereinsbehörde noch nicht gemeldet</label>}
      {!f.recordedLater && <p className="muted">Mit dem Speichern entsteht eine offene Meldung an die Vereinsbehörde (Frist vier Wochen ab der Bestellung). Die App meldet nichts selbst.</p>}
      {!check && <button disabled={busy || !complete} onClick={() => run(async () => setCheck(await api.post<Check>('/api/offices/check', input)))}>Prüfen</button>}
      {check && check.errors.map(e => <p key={e} className="error" role="alert">{e}</p>)}
      {check && check.errors.length === 0 && <>
        {check.warnings.map(w => <p key={w} className="warning">{w}</p>)}
        {check.warnings.length > 0 ? <label className="check"><input type="checkbox" checked={accepted} onChange={e => setAccepted(e.target.checked)} />Ich habe die Hinweise gelesen und möchte trotzdem speichern.</label>
          : <p className="ok">Keine Einwände. Bitte noch speichern.</p>}
        <button disabled={busy || (check.warnings.length > 0 && !accepted)} onClick={() => run(async () => { await api.post('/api/offices', { ...input, confirmWarnings: accepted }); onSaved() })}>Speichern</button>
      </>}
      <ErrorBox error={error ?? memberError} />
    </Card>
  )
}
