import { useState } from 'react'
import { api } from '../api'
import { Badge, Card, ErrorBox, useAction, useLoad } from '../ui'

type OutboxMail = {
  id: string; createdAt: string; to: string; subject: string; kind: string | null; status: 'Queued' | 'Sent' | 'Failed'
  attempts: number; nextAttemptAt: string; lastError: string | null; sentAt: string | null
}

const when = (d: string | null) => (d ? new Date(d).toLocaleString('de-AT', { dateStyle: 'short', timeStyle: 'short' }) : '')

/** Mails waiting in the outbox or failed for good, with a button to try again. */
export default function MailOutbox() {
  const [status, setStatus] = useState('')
  const [mails, error, reload] = useLoad(() => api.get<OutboxMail[]>(`/api/mail-outbox${status ? `?status=${status}` : ''}`), [status])
  const [run, actionError, busy] = useAction(reload)
  const [sentTo, setSentTo] = useState<string | null>(null)

  return (
    <div id="postausgang"><Card title="Postausgang" actions={<>
      <select aria-label="Status" value={status} onChange={e => setStatus(e.target.value)}>
        <option value="">Offen und fehlgeschlagen</option>
        <option value="Queued">Wartend</option>
        <option value="Failed">Fehlgeschlagen</option>
        <option value="Sent">Verschickt</option>
      </select>
      <button className="secondary" onClick={reload}>Aktualisieren</button>
    </>}>
      <ErrorBox error={error ?? actionError} />
      <div className="row">
        <button className="secondary" disabled={busy} onClick={() => run(async () => { setSentTo(null); setSentTo((await api.post<{ to: string }>('/api/mail-outbox/test')).to) })}>Test-E-Mail an mich senden</button>
      </div>
      {sentTo && <p role="status">Die Test-E-Mail an {sentTo} ist unterwegs. Schau in ein paar Minuten in dein Postfach und in den Spam-Ordner. Ob der Versand geklappt hat, siehst du hier unter „Verschickt“.</p>}
      {mails && mails.length === 0 && <p className="muted">Keine Mails.</p>}
      <table><tbody>{(mails ?? []).map(m => (
        <tr key={m.id}>
          <td>
            {m.subject}<br />
            <span className="muted">{m.to} · {when(m.createdAt)}</span>
            {m.lastError && <><br /><span className="muted">Fehler: {m.lastError}</span></>}
          </td>
          <td>
            {m.status === 'Sent' && <Badge tone="ok">verschickt {when(m.sentAt)}</Badge>}
            {m.status === 'Queued' && <Badge tone={m.attempts > 0 ? 'warn' : 'neutral'}>
              {m.attempts > 0 ? `${m.attempts}. Versuch fehlgeschlagen, nächster ${when(m.nextAttemptAt)}` : 'wartet'}
            </Badge>}
            {m.status === 'Failed' && <Badge tone="bad">fehlgeschlagen nach {m.attempts} Versuchen</Badge>}
          </td>
          <td>{m.status !== 'Sent' && (
            <button className="secondary" disabled={busy} onClick={() => run(() => api.post(`/api/mail-outbox/${m.id}/retry`))}>Erneut senden</button>
          )}</td>
        </tr>
      ))}</tbody></table>
    </Card></div>
  )
}
