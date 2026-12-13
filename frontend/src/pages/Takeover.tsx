import { useSearchParams } from 'react-router-dom'
import { api, date } from '../api'
import Duplicates from '../takeover/Duplicates'
import Execute from '../takeover/Execute'
import { base, type Overview } from '../takeover/model'
import Persons from '../takeover/Persons'
import Sources from '../takeover/Sources'
import TakenOver from '../takeover/TakenOver'
import { Card, ErrorBox, useAction, useLoad } from '../ui'

/** UC-T-01 to UC-T-04: from scattered lists to members, in four steps. */
export default function Takeover() {
  const [params, setParams] = useSearchParams()
  const step = params.get('schritt') ?? 'quellen'
  const [overview, error, reload] = useLoad(() => api.get<Overview>(base))
  const o = overview
  const steps: [string, string][] = [
    ['quellen', `1. Quellen${o ? ` (${o.sources.length})` : ''}`],
    ['dubletten', `2. Dubletten${o ? ` (${o.strongSuggestions + o.weakSuggestions})` : ''}`],
    ['klaeren', `3. Klären${o ? ` (${o.open} offen)` : ''}`],
    ['uebernehmen', `4. Übernehmen${o ? ` (${o.members})` : ''}`],
    ['fertig', 'Übernommen'],
  ]
  return (
    <>
      <h1>Übernahme von Mitgliedern</h1>
      <p className="muted">Hier sammelst du Daten aus alten Listen und klärst sie. Bis zur Übernahme ist niemand davon Mitglied: keine Beiträge, keine Einladungen, keine E-Mails.</p>
      <ErrorBox error={error} />
      {o?.deletesAt && <p className={o.deletionSoon ? 'error' : 'muted'} role={o.deletionSoon ? 'alert' : undefined}>
        {o.deletionSoon && <strong>Bald gelöscht: </strong>}Alle noch nicht übernommenen Daten werden am {date(o.deletesAt)} gelöscht ({o.retentionDays} Tage nach dem letzten Import).</p>}
      <div className="steps" role="group" aria-label="Schritte">
        {steps.map(([key, label]) => <button key={key} className={key === step ? '' : 'secondary'} aria-pressed={key === step} onClick={() => setParams({ schritt: key })}>{label}</button>)}
      </div>
      {step === 'fertig' ? <TakenOver /> : o && (
        step === 'dubletten' ? <Duplicates onChange={reload} />
          : step === 'klaeren' ? <Persons overview={o} onChange={reload} />
            : step === 'uebernehmen' ? <Execute overview={o} onChange={reload} />
              : <><Sources overview={o} onChange={reload} />{o.sources.length > 0 && <DeleteAll onDone={reload} />}</>)}
    </>
  )
}

function DeleteAll({ onDone }: { onDone: () => void }) {
  const [run, error, busy] = useAction(onDone)
  return (
    <Card title="Arbeitsbereich löschen">
      <p className="muted">Löscht alle Quellen, Personen, Notizen und Links sofort. Schon übernommene Mitglieder bleiben.</p>
      <button className="secondary" disabled={busy} onClick={() => { if (confirm('Wirklich alle Daten löschen, die noch nicht übernommen sind? Das kann nicht rückgängig gemacht werden.')) void run(() => api.del(base)) }}>Alles löschen</button>
      <ErrorBox error={error} />
    </Card>
  )
}
