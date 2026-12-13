import { useState } from 'react'
import { Link } from 'react-router-dom'
import { api, date, openFile } from '../api'
import { Badge, Card, ErrorBox, Field, useAction, useLoad } from '../ui'

type Letter = { memberId: string; number: number | null; name: string; reason: 'NoAddress' | 'MailFailed' | 'NoMail'; hasPostalAddress: boolean; deliveredOn: string | null; recordedBy: string | null; late: boolean }
type Letters = { invited: number; byLetter: number; open: number; lastDay: string; daysLeft: number; letters: Letter[] }
type Warning = { meetingId: string; startsAt: string; open: number; lastDay: string; daysLeft: number }

const reasons = { NoAddress: 'keine E-Mail-Adresse', MailFailed: 'E-Mail nicht zustellbar', NoMail: 'bisher keine Einladung verschickt' }

/** The notice period as a fact. It never blocks the assembly. */
function period(x: { lastDay: string; daysLeft: number }) {
  if (x.daysLeft < 0) return `Die Einladungsfrist ist am ${date(x.lastDay)} abgelaufen. Das Tool sperrt die Versammlung nicht.`
  return `Zustellung spätestens am ${date(x.lastDay)} (${x.daysLeft === 0 ? 'heute' : x.daysLeft === 1 ? 'morgen' : `noch ${x.daysLeft} Tage`}).`
}

/** Members of a general assembly who cannot be reached by e-mail: print, post, record the real day. */
export function AssemblyLetters({ meetingId, onChange }: { meetingId: string; onChange: () => void }) {
  const [data, error, reload] = useLoad(() => api.get<Letters>(`/api/meetings/${meetingId}/letters`))
  const [chosen, setChosen] = useState<string[]>([])
  const [day, setDay] = useState('')
  const [run, actionError, busy] = useAction(() => { setChosen([]); reload(); onChange() })
  if (!data) return <ErrorBox error={error} />
  const open = data.letters.filter(l => !l.deliveredOn), done = data.letters.filter(l => l.deliveredOn)
  const url = `/api/meetings/${meetingId}/letters`
  return <>
    <h3>Einladungen</h3>
    <p>{data.invited} eingeladen{data.byLetter > 0 && `, davon ${data.byLetter} per Brief`}{open.length > 0 && <>, <strong>{open.length} noch nicht</strong></>}.</p>
    {open.length > 0 && <>
      <p className="warning">{open.length === 1 ? 'Für 1 Mitglied ist ein Brief nötig.' : `Für ${open.length} Mitglieder ist ein Brief nötig.`} {period(data)}</p>
      <div className="checks">{open.map(l => (
        <label key={l.memberId} className="check"><input type="checkbox" checked={chosen.includes(l.memberId)}
          onChange={() => setChosen(c => (c.includes(l.memberId) ? c.filter(x => x !== l.memberId) : [...c, l.memberId]))} />
          <span>{l.name} <Badge tone="warn">Brief nötig</Badge> <span className="muted">{reasons[l.reason]}{!l.hasPostalAddress && ', keine Postadresse gespeichert'}</span></span></label>))}</div>
        <div className="row">
          <button className="secondary" disabled={busy} onClick={() => run(() => openFile(`${url}.pdf`))}>Briefe drucken (PDF)</button>
          <button className="link" onClick={() => setChosen(chosen.length === open.length ? [] : open.map(l => l.memberId))}>{chosen.length === open.length ? 'Keine auswählen' : 'Alle auswählen'}</button>
        </div>
        <Field label="Zugestellt am (wirklicher Tag)"><input type="date" value={day} onChange={e => setDay(e.target.value)} /></Field>
        <button disabled={busy || chosen.length === 0 || !day} onClick={() => run(() => api.post(`${url}/delivered`, { memberIds: chosen, deliveredOn: day }))}>Als zugestellt vermerken{chosen.length > 0 && ` (${chosen.length})`}</button>
    </>}
    {done.length > 0 && <ul className="plain">{done.map(l => <li key={l.memberId}>{l.name}: Brief zugestellt am {date(l.deliveredOn!)} <span className="muted">vermerkt von {l.recordedBy}</span>{l.late && <> <Badge tone="warn">nach Fristende</Badge></>}
      {' '}<button className="link" disabled={busy} onClick={() => run(() => api.del(`${url}/${l.memberId}`))}>Vermerk zurücknehmen</button></li>)}</ul>}
    <ErrorBox error={actionError} />
  </>
}

export function AssemblyLetterWarnings() {
  const [list] = useLoad(() => api.get<Warning[]>('/api/meetings/assembly-letters'))
  if (!list?.length) return null
  return <Card title="Einladung zur Generalversammlung" actions={<Link className="tap" to="/sitzungen">Zu den Sitzungen</Link>}>
    {list.map(w => <p key={w.meetingId} className="warning">Generalversammlung am {date(w.startsAt)}: {w.open === 1 ? '1 Mitglied ist' : `${w.open} Mitglieder sind`} noch nicht eingeladen, Brief nötig. {period(w)}</p>)}
  </Card>
}
