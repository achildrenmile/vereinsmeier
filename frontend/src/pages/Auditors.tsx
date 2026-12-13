import { useState } from 'react'
import { api, date, download, today } from '../api'
import { bodyLabel } from '../governance/model'
import { Badge, Card, ErrorBox, Field, useAction, useLoad } from '../ui'

type Term = {
  id: string; memberId: string | null; name: string; email: string | null; appointment: 'Elected' | 'Provisional'; appointedOn: string
  resolutionId: string | null; resolutionLabel: string | null; recordedLater: boolean
  startsOn: string; plannedEnd: string; lastDay: string; firstFiscalYear: number; lastFiscalYear: number
  endedOn: string | null; endNote: string | null; state: 'Future' | 'Current' | 'Ended'; reminderSentAt: string | null
  roleGrantedAt: string | null; roleGrantedBy: string | null; roleWithdrawnAt: string | null; roleWithdrawnBy: string | null
  roleSuggestion: 'grant' | 'withdraw' | null; hints: string[]; canDelete: boolean
}
export type AuditorOverview = {
  minimum: number; valid: number; termYears: number; warnings: string[]
  lastYear: { year: number; auditors: string[]; statementDue: string; statementOn: string | null; auditDue: string; auditedOn: string | null }
  terms: Term[]
}
type Check = { errors: string[]; warnings: string[]; rolesChecked: boolean }
type Resolution = { id: string; label: string; title: string; date: string; outcome: string; body: string }
type Member = { id: string; firstName: string; lastName: string; number: number | null }

const stateText: Record<Term['state'], [string, 'ok' | 'neutral' | 'warn']> = { Future: ['beginnt später', 'warn'], Current: ['laufend', 'ok'], Ended: ['beendet', 'neutral'] }

/** Präsidium: who audits the accounts, for how long, and what has to be done about it (UC-K-05). */
export default function Auditors() {
  const [data, error, reload] = useLoad(() => api.get<AuditorOverview>('/api/auditors'))
  const [adding, setAdding] = useState(false)
  if (!data) return <ErrorBox error={error} />
  const y = data.lastYear
  const suggestions = data.terms.filter(t => t.roleSuggestion)

  return (
    <>
      <Card title="Rechnungsprüfer/innen" actions={!adding && <button onClick={() => setAdding(true)}>Funktionsperiode erfassen</button>}>
        <p><Badge tone={data.valid < data.minimum ? 'bad' : 'ok'}>{data.valid} gültig</Badge> <span className="muted">mindestens {data.minimum} nötig (§ 5 Abs. 5 VerG)</span></p>
        {data.warnings.map(w => <p key={w} className="warning">{w}</p>)}
        <h3>Rechnungsjahr {y.year}</h3>
        <dl className="facts">
          <dt>Prüfen laut Funktionsperiode</dt><dd>{y.auditors.join(', ') || 'niemand'}</dd>
          <dt>Abschluss bis</dt><dd>{date(y.statementDue)}{y.statementOn && `, abgeschlossen am ${date(y.statementOn)}`}</dd>
          <dt>Prüfung bis</dt><dd>{date(y.auditDue)}{y.auditedOn && `, geprüft am ${date(y.auditedOn)}`}</dd>
        </dl>
        <ErrorBox error={error} />
      </Card>

      {suggestions.length > 0 && <Card title="Rollen im Login-System">
        <p className="muted">Die App vergibt und entzieht keine Rollen. Bitte die Rolle „rechnungspruefer“ im Login-System ändern und hier abhaken. Nach dem Ende einer Periode erst entziehen, wenn die letzte Prüfung erledigt ist; spätere Rechnungsjahre sieht die Person auch mit Rolle nicht.</p>
        {suggestions.map(t => <RoleItem key={t.id} t={t} onDone={reload} />)}
      </Card>}

      {adding && <NewTerm termYears={data.termYears} onClose={() => setAdding(false)} onSaved={() => { setAdding(false); reload() }} />}

      {data.terms.map(t => <TermCard key={t.id} t={t} onDone={reload} />)}
      {data.terms.length === 0 && !adding && <Card><p className="muted">Noch keine Funktionsperiode erfasst. Ohne sie sehen Konten mit der Rolle „rechnungspruefer“ keine Finanzdaten.</p></Card>}
    </>
  )
}

function RoleItem({ t, onDone }: { t: Term; onDone: () => void }) {
  const [run, error, busy] = useAction(onDone)
  const grant = t.roleSuggestion === 'grant'
  return (
    <div className="choice">
      <div>{t.name}: Rolle {grant ? 'vergeben' : 'entziehen'}<br /><span className="muted">{date(t.startsOn)} bis {date(t.lastDay)}</span></div>
      <button className="secondary" disabled={busy} onClick={() => run(() => api.post(`/api/auditors/${t.id}/role-${grant ? 'granted' : 'withdrawn'}`))}>{grant ? 'Ist vergeben' : 'Ist entzogen'}</button>
      <ErrorBox error={error} />
    </div>
  )
}

function TermCard({ t, onDone }: { t: Term; onDone: () => void }) {
  const [mode, setMode] = useState<'end' | 'contact' | 'delete' | null>(null)
  const [end, setEnd] = useState({ endedOn: today(), note: '' })
  const [contact, setContact] = useState({ name: t.name, email: t.email ?? '' })
  const [run, error, busy] = useAction(() => { setMode(null); onDone() })
  const external = t.memberId == null && t.email != null

  return (
    <Card title={t.name} actions={<Badge tone={stateText[t.state][1]}>{stateText[t.state][0]}</Badge>}>
      <dl className="facts">
        <dt>Funktionsperiode</dt><dd>{date(t.startsOn)} bis {date(t.lastDay)}{t.lastDay !== t.plannedEnd && ` (geplant bis ${date(t.plannedEnd)})`}</dd>
        <dt>Rechnungsjahre</dt><dd>{t.lastFiscalYear < t.firstFiscalYear ? 'keine' : t.firstFiscalYear === t.lastFiscalYear ? t.firstFiscalYear : `${t.firstFiscalYear} bis ${t.lastFiscalYear}`}</dd>
        <dt>Bestellung</dt><dd>{t.appointment === 'Elected' ? 'von der Generalversammlung gewählt' : 'vom Präsidium ausgewählt, bis zur nächsten Generalversammlung'} am {date(t.appointedOn)}{t.resolutionLabel && ` (${t.resolutionLabel})`}{' '}
          {t.recordedLater && <Badge>nachträglich erfasst</Badge>}</dd>
        <dt>Person</dt><dd>{t.memberId ? 'Mitglied' : external ? `extern, ${t.email}` : 'extern'}</dd>
        {t.endedOn && <><dt>Ausgeschieden</dt><dd>{date(t.endedOn)}{t.endNote && `: ${t.endNote}`}</dd></>}
        {t.roleGrantedAt && <><dt>Rolle vergeben</dt><dd>{date(t.roleGrantedAt)}, {t.roleGrantedBy}</dd></>}
        {t.roleWithdrawnAt && <><dt>Rolle entzogen</dt><dd>{date(t.roleWithdrawnAt)}, {t.roleWithdrawnBy}</dd></>}
        {t.reminderSentAt && <><dt>Erinnerung verschickt</dt><dd>{date(t.reminderSentAt)}</dd></>}
      </dl>
      {t.hints.map(h => <p key={h} className="warning">{h}</p>)}
      <div className="row">
        {t.state === 'Current' && !t.endedOn && <button className="secondary" onClick={() => setMode('end')}>Vorzeitig beenden</button>}
        {external && <button className="secondary" onClick={() => setMode('contact')}>Kontakt ändern</button>}
        {external && <button className="secondary" disabled={busy} onClick={() => run(() => download(`/api/auditors/${t.id}/export`, 'datenauskunft.json'))}>Datenauskunft (JSON)</button>}
        {t.canDelete && <button className="link" onClick={() => setMode('delete')}>Fehleintrag löschen</button>}
      </div>
      {mode === 'end' && <>
        <div className="grid2">
          <Field label="Ausgeschieden am"><input type="date" min={t.startsOn} max={today()} value={end.endedOn} onChange={e => setEnd({ ...end, endedOn: e.target.value })} /></Field>
          <Field label="Anmerkung (optional)"><input maxLength={500} value={end.note} onChange={e => setEnd({ ...end, note: e.target.value })} /></Field>
        </div>
        <p className="muted">Das Rechnungsjahr des Ausscheidens und spätere gehören dann nicht mehr zur Funktionsperiode. Bis zur nächsten Generalversammlung kann das Präsidium per Beschluss eine Ersatzperson auswählen.</p>
        <div className="row"><button disabled={busy || !end.endedOn} onClick={() => run(() => api.post(`/api/auditors/${t.id}/end`, end))}>Beenden</button><button className="link" onClick={() => setMode(null)}>Abbrechen</button></div>
      </>}
      {mode === 'contact' && <>
        <div className="grid2">
          <Field label="Name"><input value={contact.name} onChange={e => setContact({ ...contact, name: e.target.value })} /></Field>
          <Field label="E-Mail des Login-Kontos"><input type="email" value={contact.email} onChange={e => setContact({ ...contact, email: e.target.value })} /></Field>
        </div>
        <p className="muted">Der Zugriff gilt danach nur noch für das Konto mit der neuen Adresse.</p>
        <div className="row"><button disabled={busy} onClick={() => run(() => api.put(`/api/auditors/${t.id}/contact`, contact))}>Speichern</button><button className="link" onClick={() => setMode(null)}>Abbrechen</button></div>
      </>}
      {mode === 'delete' && <>
        <p className="warning">Nur für irrtümliche Einträge. Wenn die Person tatsächlich bestellt war, bitte die Periode beenden.</p>
        <div className="row"><button disabled={busy} onClick={() => run(() => api.del(`/api/auditors/${t.id}`))}>Eintrag löschen</button><button className="link" onClick={() => setMode(null)}>Abbrechen</button></div>
      </>}
      <ErrorBox error={error} />
    </Card>
  )
}

const addYears = (d: string, years: number) => (d ? `${+d.slice(0, 4) + years}${d.slice(4).replace('-02-29', '-02-28')}` : '')
const yearOf = (d: string) => +d.slice(0, 4)

/** Entry in two steps: the server checks, a person confirms the independence and any warning. */
function NewTerm({ termYears, onClose, onSaved }: { termYears: number; onClose: () => void; onSaved: () => void }) {
  const [members] = useLoad(() => api.get<Member[]>('/api/members?status=Active'))
  const [resolutions, resolutionError] = useLoad(() => api.get<Resolution[]>('/api/resolutions?historic=true'))
  const period = (start: string) => ({ startsOn: start, plannedEnd: addYears(start, termYears), firstFiscalYear: yearOf(start), lastFiscalYear: yearOf(start) + termYears - 1 })
  const [f, setF] = useState({ external: false, memberId: '', name: '', email: '', appointment: 'Elected', recordedLater: false, resolutionId: '', appointedOn: '', ...period(today()) })
  const [check, setCheck] = useState<Check | null>(null)
  const [independent, setIndependent] = useState(false)
  const [accepted, setAccepted] = useState(false)
  const [run, error, busy] = useAction()
  const set = (patch: Partial<typeof f>) => { setF({ ...f, ...patch }); setCheck(null); setIndependent(false); setAccepted(false) }
  const body = f.appointment === 'Elected' ? 'GeneralAssembly' : 'Praesidium'
  const usable = (resolutions ?? []).filter(r => r.outcome === 'Adopted' && r.body === body)
  const input = {
    memberId: f.external ? null : f.memberId || null, name: f.external ? f.name : null, email: f.external ? f.email : null,
    appointment: f.appointment, recordedLater: f.recordedLater, resolutionId: f.recordedLater ? null : f.resolutionId || null,
    appointedOn: f.recordedLater ? f.appointedOn || null : null,
    startsOn: f.startsOn, plannedEnd: f.plannedEnd, firstFiscalYear: f.firstFiscalYear, lastFiscalYear: f.lastFiscalYear,
  }
  const complete = (f.external ? f.name.trim() && f.email.trim() : f.memberId) && (f.recordedLater ? f.appointedOn : f.resolutionId) && f.startsOn && f.plannedEnd

  return (
    <Card title="Funktionsperiode erfassen" actions={<button className="link" onClick={onClose}>Schließen</button>}>
      <p className="muted">Auch eine Wiederwahl ist eine neue Funktionsperiode; die alte bleibt erhalten.</p>
      <div className="grid2">
        <Field label="Person ist"><select value={f.external ? 'x' : 'm'} onChange={e => set({ external: e.target.value === 'x' })}>
          <option value="m">Mitglied</option><option value="x">extern (kein Mitglied)</option></select></Field>
        {!f.external && <Field label="Mitglied"><select value={f.memberId} onChange={e => set({ memberId: e.target.value })}>
          <option value="">bitte wählen</option>{(members ?? []).map(m => <option key={m.id} value={m.id}>{m.number} {m.firstName} {m.lastName}</option>)}</select></Field>}
        {f.external && <>
          <Field label="Name"><input maxLength={200} value={f.name} onChange={e => set({ name: e.target.value })} /></Field>
          <Field label="E-Mail des Login-Kontos"><input type="email" maxLength={200} value={f.email} onChange={e => set({ email: e.target.value })} /></Field>
        </>}
        <Field label="Bestellung"><select value={f.appointment} onChange={e => set({ appointment: e.target.value, resolutionId: '' })}>
          <option value="Elected">Wahl durch die Generalversammlung</option><option value="Provisional">Auswahl durch das Präsidium bis zur nächsten GV</option></select></Field>
        {f.recordedLater
          ? <Field label="Tatsächliches Datum der Bestellung"><input type="date" max={today()} value={f.appointedOn} onChange={e => set({ appointedOn: e.target.value, ...(e.target.value && period(e.target.value)) })} /></Field>
          : <Field label={`Beschluss (${bodyLabel(body)})`}><select value={f.resolutionId} onChange={e => {
            const r = usable.find(x => x.id === e.target.value)
            set({ resolutionId: e.target.value, ...(r && period(r.date)) })
          }}><option value="">bitte wählen</option>{usable.map(r => <option key={r.id} value={r.id}>{r.label} {r.title} ({date(r.date)})</option>)}</select></Field>}
      </div>
      <label className="check"><input type="checkbox" checked={f.recordedLater} onChange={e => set({ recordedLater: e.target.checked })} />Die Bestellung war, bevor es das Beschlussregister in der App gab (wird als nachträglich erfasst gekennzeichnet)</label>
      {!f.recordedLater && resolutions && usable.length === 0 && <p className="muted">Es gibt keinen passenden angenommenen Beschluss. Bitte zuerst unter „Sitzungen“ oder „Beschlüsse“ erfassen.</p>}
      <div className="grid2">
        <Field label="Beginn"><input type="date" value={f.startsOn} onChange={e => set({ startsOn: e.target.value })} /></Field>
        <Field label="Geplantes Ende"><input type="date" value={f.plannedEnd} onChange={e => set({ plannedEnd: e.target.value })} /></Field>
        <Field label="Erstes zu prüfendes Rechnungsjahr"><input type="number" value={f.firstFiscalYear} onChange={e => set({ firstFiscalYear: +e.target.value })} /></Field>
        <Field label="Letztes zu prüfendes Rechnungsjahr"><input type="number" value={f.lastFiscalYear} onChange={e => set({ lastFiscalYear: +e.target.value })} /></Field>
      </div>
      {!check && <button disabled={busy || !complete} onClick={() => run(async () => setCheck(await api.post<Check>('/api/auditors/check', input)))}>Prüfen</button>}
      {check && check.errors.map(e => <p key={e} className="error" role="alert">{e}</p>)}
      {check && check.errors.length === 0 && <>
        {check.warnings.map(w => <p key={w} className="warning">{w}</p>)}
        {check.warnings.length > 0 && <label className="check"><input type="checkbox" checked={accepted} onChange={e => setAccepted(e.target.checked)} />Ich habe die Hinweise gelesen und möchte trotzdem speichern.</label>}
        <div className="notice">
          <p>Rechnungsprüfer/innen müssen unabhängig und unbefangen sein. Die App prüft eine eingetragene Funktion im Präsidium und die hinterlegten Kassier-Adressen. {check.rolesChecked
            ? 'Im Login-Konto wurde keine Präsidiums- oder Kassier-Rolle gefunden.'
            : 'Die Rollen des Login-Kontos konnte die App nicht prüfen.'}</p>
          <p>Bitte selbst prüfen: {!check.rolesChecked && 'Hat die Person im Login-System die Rolle „kassier“, „praesident“ oder „vizepraesident“? '}Hat sie in den zu prüfenden Jahren Geld des Vereins verwaltet oder Buchungen gemacht? Gibt es enge familiäre oder geschäftliche Bindungen zum Präsidium?</p>
        </div>
        <label className="check"><input type="checkbox" checked={independent} onChange={e => setIndependent(e.target.checked)} />Ich habe die Unabhängigkeit geprüft.</label>
        <button disabled={busy || !independent || (check.warnings.length > 0 && !accepted)}
          onClick={() => run(async () => { await api.post('/api/auditors', { ...input, confirmedIndependence: true, confirmWarnings: accepted }); onSaved() })}>Speichern</button>
      </>}
      <ErrorBox error={error ?? resolutionError} />
    </Card>
  )
}
