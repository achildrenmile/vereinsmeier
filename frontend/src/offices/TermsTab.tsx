import { useState } from 'react'
import { api, date, today } from '../api'
import { Badge, Card, ErrorBox, Field, useAction, useLoad } from '../ui'
import NewTerm from './NewTerm'
import { endReasons, roleName, type EndReason, type OfficeChange, type OfficeOverview, type OfficeTerm } from './model'
import { AdoptedResolution } from './shared'

const stateText: Record<OfficeTerm['state'], [string, 'ok' | 'neutral' | 'warn' | 'bad']> = {
  Future: ['beginnt später', 'neutral'], Current: ['laufend', 'ok'], Expired: ['abgelaufen', 'bad'], Resigned: ['Rücktritt erklärt', 'warn'], Ended: ['beendet', 'neutral'],
}

const changeText: Record<string, string> = {
  Confirmed: 'Bestätigung', Resigned: 'Rücktritt', Ended: 'Ende', Replaced: 'Ende durch Wiederwahl oder Nachfolge', ResignationUndone: 'Rücktritt zurückgenommen',
  EndUndone: 'Ende zurückgenommen', HistoryReopened: 'Ende zurückgenommen, war Vereinsgeschichte', RoleGranted: 'Rolle vergeben', RoleWithdrawn: 'Rolle entzogen',
}

const Backdated = ({ when }: { when: boolean }) => (when ? <> <Badge tone="warn">rückwirkend eingetragen</Badge></> : null)

/** Who holds which function, since when, and what has to be done about it (UC-G-01). */
export default function TermsTab() {
  const [data, error, reload] = useLoad(() => api.get<OfficeOverview>('/api/offices'))
  const [adding, setAdding] = useState<{ memberId: string; function: string } | null>(null)
  const [run, actionError, busy] = useAction(reload)
  if (!data) return <ErrorBox error={error} />
  const current = data.terms.filter(t => t.state !== 'Ended')
  const past = data.terms.filter(t => t.state === 'Ended')
  const roles = data.terms.filter(t => t.roleSuggestion)
  const a = data.assembly

  return (
    <>
      <Card title="Präsidium" actions={!adding && <button onClick={() => setAdding({ memberId: '', function: '' })}>Funktionsperiode erfassen</button>}>
        <p><Badge tone={data.persons < data.minimum ? 'bad' : 'ok'}>{data.persons === 1 ? '1 Person' : `${data.persons} Personen`}</Badge> <span className="muted">mindestens {data.minimum} nötig (§ 5 Abs. 3 VerG)</span></p>
        {data.warnings.map(w => <p key={w} className="warning">{w}</p>)}
        <dl className="facts">
          <dt>Letzte Generalversammlung</dt><dd>{a.last ? date(a.last) : 'in der App nicht bekannt'}</dd>
          <dt>Nächste spätestens</dt><dd>{a.due ? date(a.due) : 'offen, weil die letzte nicht bekannt ist'}</dd>
          {a.planned && <><dt>Geplant</dt><dd>{date(a.planned)}</dd></>}
        </dl>
        {data.unrecorded.map(u => <div key={u.memberId} className="choice">
          <div>{u.name}: {u.function}<br /><span className="muted">ohne Funktionsperiode eingetragen</span></div>
          <div className="row">
            <button className="secondary" onClick={() => setAdding({ memberId: u.memberId, function: data.functions.find(f => f.name === u.function)?.name ?? '' })}>Nachtragen</button>
            <button className="link" disabled={busy} onClick={() => run(() => api.post(`/api/offices/unrecorded/${u.memberId}/clear`))}>Stimmt nicht mehr</button>
          </div>
        </div>)}
        <ErrorBox error={actionError ?? error} />
      </Card>

      {roles.length > 0 && <Card title="Rollen im Zugang">
        <p className="muted">Die App vergibt und entzieht keine Rollen. Bitte die Rolle im Zugang ändern und hier abhaken.</p>
        {roles.map(t => <RoleItem key={t.id} t={t} onDone={reload} />)}
      </Card>}

      {adding && <NewTerm key={adding.memberId} overview={data} initial={adding} onClose={() => setAdding(null)} onSaved={() => { setAdding(null); reload() }} />}

      {current.map(t => <TermCard key={t.id} t={t} needsSuccessor={data.resignationNeedsSuccessor} onDone={reload} />)}
      {data.terms.length === 0 && !adding && <Card><p className="muted">Noch keine Funktionsperiode erfasst.</p></Card>}
      {past.length > 0 && <details>
        <summary>Frühere Funktionsperioden ({past.length})</summary>
        {past.map(t => <TermCard key={t.id} t={t} needsSuccessor={data.resignationNeedsSuccessor} onDone={reload} />)}
      </details>}
      <Changes />
    </>
  )
}

/** Everything people did to the terms, also deleted entries. */
function Changes() {
  const [open, setOpen] = useState(false)
  return (
    <details onToggle={e => setOpen(e.currentTarget.open)}>
      <summary>Änderungen an Funktionsperioden</summary>
      {open && <ChangeList />}
    </details>
  )
}

function ChangeList() {
  const [list, error] = useLoad(() => api.get<OfficeChange[]>('/api/offices/changes'))
  return (
    <Card>
      <p className="muted">Aus dem Änderungsprotokoll, neueste zuerst. Auch gelöschte Einträge bleiben hier sichtbar.</p>
      <ErrorBox error={error} />
      {list?.length === 0 && <p className="muted">Noch keine Änderungen.</p>}
      {(list ?? []).map((c, i) => <div key={i} className="choice">
        <div><strong>{c.what}</strong>: {c.name}, {c.function}<br />
          <span className="muted">{new Date(c.at).toLocaleString('de-AT', { dateStyle: 'medium', timeStyle: 'short' })}, {c.by}</span>
          {c.fields.length > 0 && <ul>{c.fields.map(f => <li key={f.field}>{f.field}: {f.from ?? '–'} → {f.to ?? '–'}</li>)}</ul>}</div>
      </div>)}
    </Card>
  )
}

function RoleItem({ t, onDone }: { t: OfficeTerm; onDone: () => void }) {
  const [run, error, busy] = useAction(onDone)
  const grant = t.roleSuggestion === 'grant'
  return (
    <div className="choice">
      <div>{t.name}: Rolle „{roleName(t.role ?? '')}“ {grant ? 'vergeben' : 'entziehen'}<br /><span className="muted">{t.function}</span></div>
      <button className="secondary" disabled={busy} onClick={() => run(() => api.post(`/api/offices/${t.id}/role-${grant ? 'granted' : 'withdrawn'}`))}>{grant ? 'Ist vergeben' : 'Ist entzogen'}</button>
      <ErrorBox error={error} />
    </div>
  )
}

type Mode = 'confirm' | 'resign' | 'end' | 'undo' | 'delete'

function TermCard({ t, needsSuccessor, onDone }: { t: OfficeTerm; needsSuccessor: boolean; onDone: () => void }) {
  const [mode, setMode] = useState<Mode | null>(null)
  const [run, error, busy] = useAction(() => { setMode(null); onDone() })
  const [resolutionId, setResolutionId] = useState('')
  const [resign, setResign] = useState({ receivedOn: today(), effectiveOn: '', note: '' })
  const [end, setEnd] = useState({ endedOn: today(), reason: t.resignationReceivedOn ? 'Resignation' : 'EndOfTerm', note: '' })
  const [accepted, setAccepted] = useState(false)
  const choose = (m: Mode) => { setMode(m); setResolutionId(''); setAccepted(false) }
  const open = t.endedOn == null
  const running = open && t.state !== 'Future'
  const cancel = <button className="link" onClick={() => setMode(null)}>Abbrechen</button>
  const warning = t.endWarning && <>
    <p className="warning">{t.endWarning}</p>
    <label className="check"><input type="checkbox" checked={accepted} onChange={e => setAccepted(e.target.checked)} />Ich habe den Hinweis gelesen und möchte trotzdem speichern.</label>
  </>
  const blocked = busy || (t.endWarning != null && !accepted)

  return (
    <Card title={t.function} actions={<Badge tone={stateText[t.state][1]}>{stateText[t.state][0]}</Badge>}>
      <p><strong>{t.name}</strong></p>
      <dl className="facts">
        <dt>Funktionsperiode</dt><dd>{date(t.startsOn)} bis {date(t.plannedEnd)}{open && ' (geplant)'}<Backdated when={t.startBackdated} /></dd>
        <dt>Bestellung</dt><dd>{t.appointment === 'Elected' ? 'von der Generalversammlung gewählt' : 'vom Präsidium kooptiert'} am {date(t.appointedOn)}{t.resolutionLabel && ` (${t.resolutionLabel})`}{' '}
          {t.recordedLater && <Badge>nachgetragen</Badge>}<Backdated when={t.appointmentBackdated} /></dd>
        {t.appointment === 'Coopted' && <><dt>Bestätigung</dt><dd>{t.confirmedOn ? `${date(t.confirmedOn)}${t.confirmationLabel ? ` (${t.confirmationLabel})` : ''}`
          : t.confirmationOpen ? <Badge tone="warn">Bestätigung durch Generalversammlung offen</Badge> : 'keine'}</dd></>}
        {t.resignationReceivedOn && <><dt>Rücktritt eingelangt</dt><dd>{date(t.resignationReceivedOn)}</dd></>}
        {t.endedOn && <><dt>{t.state === 'Ended' ? 'Beendet ab' : 'Endet ab'}</dt><dd>{date(t.endedOn)}{t.endReason && `, ${endReasons[t.endReason]}`}{t.endLabel && ` (${t.endLabel})`}<Backdated when={t.endBackdated} /></dd></>}
        {t.endNote && <><dt>Anmerkung</dt><dd>{t.endNote}</dd></>}
        {t.roleGrantedAt && <><dt>Rolle vergeben</dt><dd>{date(t.roleGrantedAt)}, {t.roleGrantedBy}</dd></>}
        {t.roleWithdrawnAt && <><dt>Rolle entzogen</dt><dd>{date(t.roleWithdrawnAt)}, {t.roleWithdrawnBy}</dd></>}
        <dt>Erfasst</dt><dd>{date(t.recordedAt)}, {t.recordedBy}</dd>
        {t.changedAt && <><dt>Zuletzt geändert</dt><dd>{date(t.changedAt)}, {t.changedBy}: {changeText[t.lastChange ?? ''] ?? t.lastChange}</dd></>}
      </dl>
      {!mode && <div className="row">
        {t.confirmationOpen && <button className="secondary" onClick={() => choose('confirm')}>Bestätigung eintragen</button>}
        {open && !t.resignationReceivedOn && <button className="secondary" onClick={() => choose('resign')}>Rücktritt eintragen</button>}
        {running && <button className="secondary" onClick={() => choose('end')}>Ende eintragen</button>}
        {t.canReport && <button className="secondary" disabled={busy} onClick={() => run(() => api.post('/api/authority-reports', { kind: t.canReport, officeTermId: t.id }))}>
          {t.canReport === 'Departure' ? 'Ausscheiden melden (freiwillig)' : 'Meldung an die Behörde anlegen'}</button>}
        {(t.endedOn || t.resignationReceivedOn) && <button className="link" onClick={() => choose('undo')}>{t.endedOn ? 'Ende zurücknehmen' : 'Rücktritt zurücknehmen'}</button>}
        {t.canDelete && <button className="link" onClick={() => choose('delete')}>Fehleintrag löschen</button>}
      </div>}
      {mode === 'confirm' && <>
        <AdoptedResolution body="GeneralAssembly" value={resolutionId} onChange={setResolutionId} label="Beschluss der Generalversammlung" />
        <div className="row"><button disabled={busy || !resolutionId} onClick={() => run(() => api.post(`/api/offices/${t.id}/confirm`, { resolutionId }))}>Bestätigung speichern</button>{cancel}</div>
      </>}
      {mode === 'resign' && <>
        <div className="grid2">
          <Field label="Erklärung eingelangt am"><input type="date" max={today()} value={resign.receivedOn} onChange={e => setResign({ ...resign, receivedOn: e.target.value })} /></Field>
          {!needsSuccessor && <Field label="Wirksam ab (erster Tag ohne Funktion)"><input type="date" value={resign.effectiveOn} onChange={e => setResign({ ...resign, effectiveOn: e.target.value })} /></Field>}
          <Field label="Anmerkung (optional)"><input maxLength={500} value={resign.note} onChange={e => setResign({ ...resign, note: e.target.value })} /></Field>
        </div>
        {needsSuccessor ? <p className="muted">Laut Einstellungen wird der Rücktritt erst mit der Nachfolge wirksam. Bis dahin bleibt die Funktion und wird als „Rücktritt erklärt“ angezeigt.</p> : warning}
        <div className="row"><button disabled={(needsSuccessor ? busy : blocked || !resign.effectiveOn) || !resign.receivedOn}
          onClick={() => run(() => api.post(`/api/offices/${t.id}/resign`, { receivedOn: resign.receivedOn, effectiveOn: resign.effectiveOn || null, note: resign.note, confirmWarnings: accepted }))}>Rücktritt speichern</button>{cancel}</div>
      </>}
      {mode === 'end' && <>
        <p className="muted">Bei Wiederwahl oder Nachfolge bitte eine neue Funktionsperiode erfassen; die bisherige endet damit.</p>
        <div className="grid2">
          <Field label="Erster Tag ohne Funktion"><input type="date" min={t.startsOn} max={today()} value={end.endedOn} onChange={e => setEnd({ ...end, endedOn: e.target.value })} /></Field>
          <Field label="Grund"><select value={end.reason} onChange={e => setEnd({ ...end, reason: e.target.value })}>
            {(Object.keys(endReasons) as EndReason[]).filter(r => r !== 'Resignation' || t.resignationReceivedOn).map(r => <option key={r} value={r}>{endReasons[r]}</option>)}</select></Field>
          {end.reason === 'Removal' && <AdoptedResolution value={resolutionId} onChange={setResolutionId} label="Beschluss über die Enthebung (optional)" />}
          <Field label="Anmerkung (optional)"><input maxLength={500} value={end.note} onChange={e => setEnd({ ...end, note: e.target.value })} /></Field>
        </div>
        {warning}
        <div className="row"><button disabled={blocked || !end.endedOn}
          onClick={() => run(() => api.post(`/api/offices/${t.id}/end`, { ...end, resolutionId: end.reason === 'Removal' ? resolutionId || null : null, confirmWarnings: accepted }))}>Ende speichern</button>{cancel}</div>
      </>}
      {mode === 'undo' && <>
        <p className="warning">{t.history
          ? `Achtung: Dieser Eintrag ist nur Vereinsgeschichte. Ohne Ende gilt ${t.name} ab sofort wieder als ${t.function}, mit Stimme im Präsidium und allen Erinnerungen. War die Person nur früher im Amt, bitte nicht zurücknehmen.`
          : 'Nur für irrtümliche Einträge. Die Funktion läuft danach wieder weiter; das Änderungsprotokoll behält beide Einträge.'}</p>
        <div className="row"><button disabled={busy} onClick={() => run(() => api.post(`/api/offices/${t.id}/undo-end`))}>Zurücknehmen</button>{cancel}</div>
      </>}
      {mode === 'delete' && <>
        <p className="warning">Nur für irrtümliche Einträge. Wenn die Person tatsächlich bestellt war, bitte das Ende eintragen.</p>
        <div className="row"><button disabled={busy} onClick={() => run(() => api.del(`/api/offices/${t.id}`))}>Eintrag löschen</button>{cancel}</div>
      </>}
      <ErrorBox error={error} />
    </Card>
  )
}
