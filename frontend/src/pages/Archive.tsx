import { useEffect } from 'react'
import { useSearchParams } from 'react-router-dom'
import { Batches } from '../archive/Batches'
import { Filed, PendingList } from '../archive/Documents'
import { base, type Overview } from '../archive/model'
import { api } from '../api'
import { ErrorBox, useLoad } from '../ui'

/** UC-T-06: the paper archive. Scans are read in the background; a person confirms every document before it is filed. */
export default function Archive() {
  const [params, setParams] = useSearchParams()
  const tab = params.get('tab') ?? 'stapel'
  const [overview, error, reload] = useLoad(() => api.get<Overview>(base))
  const waiting = overview?.batches.reduce((n, b) => n + b.waiting, 0) ?? 0
  // While files are being read, the numbers are fetched again.
  useEffect(() => {
    if (waiting === 0) return
    const t = setInterval(reload, 4000)
    return () => clearInterval(t)
  }, [waiting, reload])
  const tabs: [string, string][] = [
    ['stapel', 'Stapel'],
    ['fragen', `Fragen${overview ? ` (${overview.questions})` : ''}`],
    ['bestaetigen', `Zu bestätigen${overview ? ` (${overview.batches.reduce((n, b) => n + b.toConfirm, 0)})` : ''}`],
    ['abgelegt', `Abgelegt${overview?.due ? ` (${overview.due} fällig)` : ''}`],
  ]
  return (
    <>
      <h1>Papierarchiv</h1>
      <p className="muted">Hier legst du gescannte Unterlagen aus dem Vereinsordner ab. Die App liest sie auf dem eigenen Server und macht Vorschläge. Abgelegt wird erst, wenn du bestätigst.
        Anträge und Schreiben enthalten Daten Dritter: Der Zugang ist dem Präsidium vorbehalten.</p>
      <ErrorBox error={error} />
      <div className="steps" role="group" aria-label="Bereiche">
        {tabs.map(([key, label]) => <button key={key} className={key === tab ? '' : 'secondary'} aria-pressed={key === tab} onClick={() => setParams({ tab: key })}>{label}</button>)}
      </div>
      {tab === 'fragen' ? <PendingList status="Question" onChange={reload} />
        : tab === 'bestaetigen' ? <PendingList status="Suggested" onChange={reload} />
          : tab === 'abgelegt' ? <Filed onChange={reload} />
            : overview && <Batches overview={overview} onChange={reload} />}
    </>
  )
}
