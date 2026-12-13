import { useState } from 'react'
import { api, date } from '../api'
import { Badge, Card, ErrorBox, useAction, useLoad } from '../ui'
import { base } from './model'

type Login = 'None' | 'Invited' | 'Linked' | 'Unavailable'
type Member = { id: string; number: number | null; name: string; email: string; takenOverAt: string; takenOverBy: string | null; entryDate: string | null; resolution: string | null; login: Login }
const loginText: Record<Login, [string, 'ok' | 'warn' | 'neutral']> = {
  None: ['noch nicht eingeladen', 'neutral'], Invited: ['eingeladen', 'neutral'], Linked: ['Zugang aktiv', 'ok'], Unavailable: ['Einladung nicht möglich', 'neutral'],
}

/** Members created by a takeover. Inviting them is always a separate step by a person. */
export default function TakenOver() {
  const [members, error, reload] = useLoad(() => api.get<Member[]>(`${base}/members`))
  return (
    <Card title="Übernommene Mitglieder">
      <p className="muted">Niemand wird automatisch benachrichtigt. Wer „Mein Bereich“ nutzen soll, bekommt von dir eine Einladung.</p>
      <ErrorBox error={error} />
      {members?.length === 0 && <p>Noch niemand.</p>}
      {members?.map(m => <Row key={m.id} m={m} onDone={reload} />)}
    </Card>
  )
}

function Row({ m, onDone }: { m: Member; onDone: () => void }) {
  const [run, error, busy] = useAction(onDone)
  const [sent, setSent] = useState(false)
  const [label, tone] = loginText[m.login]
  return (
    <div className="choice">
      <div>
        <strong>{m.name}</strong> <span className="muted">Nr. {m.number}</span>
        <div className="muted">Übernommen am {date(m.takenOverAt)}{m.takenOverBy && ` von ${m.takenOverBy}`}{m.resolution && `, Beschluss ${m.resolution}`}. Eintritt: {date(m.entryDate) || 'unbekannt'}.</div>
        <Badge tone={tone}>{label}</Badge>
        {sent && <span role="status" className="ok"> Einladung verschickt.</span>}
        <ErrorBox error={error} />
      </div>
      {(m.login === 'None' || m.login === 'Invited') && (m.email
        ? <button className="secondary" disabled={busy} onClick={() => run(async () => { await api.post(`/api/onboarding/members/${m.id}/invite`); setSent(true) })}>{m.login === 'None' ? 'Zum Zugang einladen' : 'Erneut einladen'}</button>
        : <span className="muted">keine E-Mail-Adresse</span>)}
    </div>
  )
}
