import { useEffect, useState } from 'react'
import { api, date, openFile } from '../api'
import { Confirm } from '../privacy/shared'
import { Badge, Card, ErrorBox, useAction, useLoad } from '../ui'
import { kindText, mails, persons, size, stateText, url, when, type CircularMail, type Recipient } from './model'

/** A sent circular mail: text in the archive, delivery per recipient, sending failed ones again. */
export default function SentMail({ m, reload }: { m: CircularMail; reload: () => void }) {
  const [recipients, error, reloadList] = useLoad(() => api.get<Recipient[]>(`${url}/${m.id}/recipients`), [m.id])
  const [msg, setMsg] = useState('')
  const refresh = () => { reload(); reloadList() }
  const [run, actionError, busy] = useAction(refresh)
  const d = m.delivery
  const waiting = d?.waiting ?? 0

  useEffect(() => {
    if (waiting === 0) return
    const timer = setInterval(refresh, 10_000)
    return () => clearInterval(timer)
  })

  const resend = (body: object) => run(async () => { setMsg(''); await api.post(`${url}/${m.id}/resend`, body); setMsg('Wird noch einmal verschickt.') })
  return (
    <>
      <Card title={m.subject}>
        <dl className="facts">
          <dt>Art</dt><dd>{kindText[m.kind]}</dd>
          <dt>Verschickt</dt><dd>{when(m.sentAt)} von {m.sentBy}</dd>
          <dt>Empfänger</dt><dd>{mails(m.recipientCount)} an {persons(m.personCount)}{m.leftOutCount > 0 && `; ${persons(m.leftOutCount)} nicht dabei (${m.kind === 'Advertising' ? 'keine Einwilligung' : 'abbestellt'})`}</dd>
          <dt>Antworten an</dt><dd>{m.replyTo}</dd>
          {m.confirmedNoAdvertising && <><dt>Bestätigt</dt><dd>enthält keine Werbung</dd></>}
          {m.resentAt && <><dt>Wiederholt</dt><dd>zuletzt {when(m.resentAt)} von {m.resentBy}</dd></>}
        </dl>
        <pre className="preview">{m.body}</pre>
        {m.attachments.length > 0 && <><h3>Anhänge</h3><ul className="plain">{m.attachments.map(a => <li key={a.id}>
          <button className="link name" onClick={() => run(() => openFile(`${url}/${m.id}/attachments/${a.id}`))}>{a.name}</button> <span className="muted">{size(a.size)}</span></li>)}</ul></>}
      </Card>

      <Card title="Zustellung" actions={d && <button className="secondary" onClick={refresh}>Aktualisieren</button>}>
        {!d ? <p className="muted">Die Empfängerliste wurde am {date(m.recipientsDeletedAt)} nach Ablauf der Frist gelöscht.{m.stoppedAt && ` Der Versand wurde am ${when(m.stoppedAt)} von ${m.stoppedBy} gestoppt, ${mails(m.stoppedCount)} nicht verschickt.`}</p> : <>
          <p className="badges" role="status">
            <Badge tone="ok">{d.sent} verschickt</Badge>
            {d.waiting > 0 && <Badge>{d.waiting} warten</Badge>}
            {d.failed > 0 && <Badge tone="bad">{d.failed} fehlgeschlagen</Badge>}
            {d.unclear > 0 && <Badge tone="warn">{d.unclear} unklar</Badge>}
            {d.stopped > 0 && <Badge>{d.stopped} nicht verschickt</Badge>}
          </p>
          <p className="muted">„Verschickt“ heißt: Der E-Mail-Anbieter hat die E-Mail angenommen. Kommt sie später zurück, landet die Meldung im Postfach des Absenders.</p>
          {m.stoppedAt && <p className="notice-line" role="status"><strong>Gestoppt am {when(m.stoppedAt)} von {m.stoppedBy}.</strong> {mails(d.sent)} {d.sent === 1 ? 'war' : 'waren'} schon verschickt, {d.stopped} {d.stopped === 1 ? 'wurde' : 'wurden'} nicht verschickt, bei {d.unclear} ist es unklar.{d.waiting > 0 && ` ${mails(d.waiting)} ${d.waiting === 1 ? 'wird' : 'werden'} gerade übergeben.`} Dieses Rundschreiben kann nicht noch einmal verschickt werden.</p>}
          {!m.stoppedAt && d.waiting > 0 && <Confirm label="Versand stoppen" yes="Ja, Versand stoppen" disabled={busy}
            question="Alle E-Mails stoppen, die noch nicht verschickt sind? Bereits verschickte kommen trotzdem an. Danach kann dieses Rundschreiben nicht mehr weiter oder noch einmal verschickt werden."
            onYes={() => run(async () => { setMsg(''); await api.post(`${url}/${m.id}/stop`) })} />}
          {!m.stoppedAt && d.failed > 0 && <button disabled={busy} onClick={() => resend({})}>Fehlgeschlagene noch einmal verschicken ({d.failed})</button>}
          {msg && <p className="ok" role="status">{msg}</p>}
        </>}
        <ErrorBox error={error ?? actionError} />
        {(recipients ?? []).map(r => <div key={r.id} className="choice">
          <div>{r.names.join(', ') || 'ehemaliges Mitglied'}<div className="muted">{r.address}{r.sentAt && `, ${when(r.sentAt)}`}</div>{r.detail && <div className="muted">{r.detail}</div>}
            {r.state === 'Unclear' && !m.stoppedAt && <Confirm label="Trotzdem noch einmal verschicken" yes="Ja, noch einmal verschicken" disabled={busy}
              question="Vielleicht ist diese E-Mail schon angekommen. Dann bekommt die Person sie doppelt. Trotzdem verschicken?" onYes={() => resend({ recipientId: r.id, althoughUnclear: true })} />}
          </div>
          <Badge tone={stateText[r.state][1]}>{stateText[r.state][0]}</Badge>
        </div>)}
      </Card>
    </>
  )
}
