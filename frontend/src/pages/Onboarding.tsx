import { useState } from 'react'
import { Link } from 'react-router-dom'
import { api, date } from '../api'
import { Badge, Card, ErrorBox, useAction, useLoad } from '../ui'

type Item = { id: string; kind: 'TelegramGroup' | 'CourseTelegram' | 'CourseWebsite'; blocked: boolean; createdAt: string; doneAt: string | null; doneBy: string | null }
type Login = 'None' | 'Invited' | 'Linked' | 'Unavailable'
type Entry = { memberId: string; memberName: string; callSign: string | null; courseName: string | null; items: Item[]; login: Login; hasEmail: boolean }

const itemText: Record<Item['kind'], string> = {
  TelegramGroup: 'In die Telegram-Gruppe des Vereins aufgenommen',
  CourseTelegram: 'In den Telegram-Kanal zum Kurs aufgenommen',
  CourseWebsite: 'Kurszugang auf der Website freigeschaltet',
}
const loginText: Record<Login, [string, 'ok' | 'warn' | 'neutral']> = {
  None: ['noch nicht eingeladen', 'warn'],
  Invited: ['eingeladen', 'neutral'],
  Linked: ['Zugang aktiv', 'ok'],
  Unavailable: ['Einladung nicht möglich', 'neutral'],
}

const isDone = (e: Entry) => e.items.every(i => i.doneAt) && (e.login !== 'None' || !e.hasEmail)

/** Checklist after admission, ticked by hand (UC-M-10). */
export default function Onboarding() {
  const [entries, error, reload] = useLoad(() => api.get<Entry[]>('/api/onboarding'))
  const [all, setAll] = useState(false)
  const shown = (entries ?? []).filter(e => all || !isDone(e))

  return (
    <>
      <Card title="Onboarding">
        <p className="muted">Was nach der Aufnahme noch von Hand zu tun ist.</p>
        <label className="check"><input type="checkbox" checked={all} onChange={e => setAll(e.target.checked)} />Auch fertige anzeigen</label>
        <ErrorBox error={error} />
        {entries && shown.length === 0 && <p className="muted">Alles erledigt.</p>}
      </Card>
      {shown.map(e => <Checklist key={e.memberId} entry={e} onChange={reload} />)}
    </>
  )
}

function Checklist({ entry: e, onChange }: { entry: Entry; onChange: () => void }) {
  const [run, error, busy] = useAction(onChange)
  const [msg, setMsg] = useState<string | null>(null)
  const [label, tone] = loginText[e.login] ?? [e.login, 'neutral']
  const act = (url: string, text: string) => run(async () => { setMsg(null); await api.post(url); setMsg(text) })

  return (
    <Card title={[e.memberName, e.callSign].filter(Boolean).join(', ')} actions={isDone(e) ? <Badge tone="ok">fertig</Badge> : undefined}>
      {e.courseName && <p className="muted">Kurs: {e.courseName}</p>}
      {e.items.map(i => (
        <div key={i.id} className="choice">
          <div>
            {itemText[i.kind] ?? i.kind}
            {i.doneAt && <div className="muted">Erledigt am {date(i.doneAt)}{i.doneBy && ` von ${i.doneBy}`}</div>}
            {i.blocked && !i.doneAt && <div className="muted">Gesperrt, bis die Kursgebühr bezahlt ist. Bestätigen kannst du sie beim <Link to="/antraege">Antrag</Link>.</div>}
          </div>
          {i.doneAt
            ? <button className="link" disabled={busy} aria-label={`Wieder öffnen: ${itemText[i.kind]}`} onClick={() => act(`/api/onboarding/items/${i.id}/reopen`, 'Wieder geöffnet.')}>Wieder öffnen</button>
            : <button className="secondary" disabled={busy || i.blocked} aria-label={`Erledigt: ${itemText[i.kind]}`} onClick={() => act(`/api/onboarding/items/${i.id}/done`, 'Erledigt.')}>Erledigt</button>}
        </div>
      ))}
      <div className="choice">
        <div>
          Zugang zu „Mein Bereich“ <Badge tone={tone}>{label}</Badge>
          {e.login === 'None' && !e.hasEmail && <div className="muted">Ohne E-Mail-Adresse ist keine Einladung möglich.</div>}
          {e.login === 'None' && e.hasEmail && <div className="muted">Die Person hat noch keine Einladung bekommen. Mit „Einladen“ schickst du ihr eine E-Mail.</div>}
          {e.login === 'Invited' && <div className="muted">Die Einladung ist verschickt. Der Zugang ist aktiv, sobald er mit dem Mitgliedseintrag verknüpft ist.</div>}
          {e.login === 'Unavailable' && <div className="muted">Einladungen sind hier nicht eingerichtet, das erledigt der Betreiber. Bis dahin legst du den Zugang von Hand an.</div>}
        </div>
        {e.hasEmail && (e.login === 'None' || e.login === 'Invited') && <button className="secondary" disabled={busy}
          onClick={() => act(`/api/onboarding/members/${e.memberId}/invite`, 'Einladung verschickt.')}>{e.login === 'None' ? 'Einladen' : 'Einladung erneut senden'}</button>}
      </div>
      <div role="status">{msg && <p className="ok">{msg}</p>}</div>
      <ErrorBox error={error} />
    </Card>
  )
}
