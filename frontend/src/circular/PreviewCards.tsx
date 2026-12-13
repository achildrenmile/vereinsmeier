import { useState } from 'react'
import { api } from '../api'
import { emblemUrl, logoUrl } from '../config'
import { Card, ErrorBox, useAction } from '../ui'
import { kindText, mails, persons, url, type CircularMail, type Kind, type Preview } from './model'

/** What would be sent, the test mail and the confirmation with the number of mails. */
export default function PreviewCards({ id, kind, p, ownAddress, onSent }: { id: string; kind: Kind; p: Preview; ownAddress: string | null; onSent: (m: CircularMail) => void }) {
  const [asking, setAsking] = useState(false)
  const [noAds, setNoAds] = useState(false)
  const [tested, setTested] = useState<string | null>(null)
  const [run, error, busy] = useAction()
  const [send, sendError, sending] = useAction()
  // The logo is an attachment of the real mail; the frame runs no scripts and opens no links.
  const image = (path: string | null) => new URL(path ?? '/', location.origin).href
  const html = p.html.replaceAll('cid:logo', image(logoUrl())).replaceAll('cid:emblem', image(emblemUrl()))
  return (
    <>
      <Card title="Vorschau">
        <dl className="facts">
          <dt>Art</dt><dd>{kindText[kind]}</dd>
          <dt>Von</dt><dd>{p.from}</dd>
          <dt>Antworten an</dt><dd>{p.replyTo ?? 'nicht eingestellt'}</dd>
          <dt>Betreff</dt><dd>{p.subject}</dd>
        </dl>
        <p className="muted">So sieht die erste Person die E-Mail:</p>
        <iframe className="mail-frame" title="Vorschau der E-Mail" sandbox="" srcDoc={html} />
        <details><summary>Als reiner Text</summary><pre className="preview">{p.text}</pre></details>
        {ownAddress
          ? <button className="secondary" disabled={busy} onClick={() => run(async () => { setTested(null); setTested((await api.post<{ to: string }>(`${url}/${id}/test`)).to) })}>Test an mich schicken ({ownAddress})</button>
          : <p className="muted">Für einen Testversand braucht dein Zugang eine bestätigte E-Mail-Adresse.</p>}
        {tested && <p className="ok" role="status">Die Test-E-Mail an {tested} ist unterwegs.</p>}
        <ErrorBox error={error} />
      </Card>

      <Card title={`Empfänger: ${mails(p.count)} an ${persons(p.persons)}`}>
        {p.leftOut > 0 && <p className="notice-line">{persons(p.leftOut)} aus deiner Auswahl {p.leftOut === 1 ? 'ist' : 'sind'} nicht dabei: {kind === 'Advertising' ? 'Einwilligung zu Werbung fehlt' : 'Vereinsinformationen abbestellt'}.</p>}
        {p.unreachable.length > 0 && <div className="warning">
          <strong>Ohne E-Mail, bitte anders informieren:</strong>
          <ul>{p.unreachable.map((u, i) => <li key={i}>{u.name} ({u.reason})</li>)}</ul>
        </div>}
        {p.count > 0 && <details open={p.count <= 10}><summary>Alle Empfänger anzeigen</summary>
          <ul className="plain">{p.recipients.map(r => <li key={r.address} className="choice"><div>{r.names.join(', ')}<div className="muted">{r.address}</div></div></li>)}</ul>
        </details>}
      </Card>

      <Card title="Verschicken">
        {p.problems.length > 0
          ? <div className="warning" role="alert"><strong>Vor dem Verschicken:</strong><ul>{p.problems.map(x => <li key={x}>{x}</li>)}</ul></div>
          : <>
            {p.hours > 0 && <p>Pro Stunde gehen höchstens {p.perHour} Rundschreiben-E-Mails hinaus. Bis alle verschickt sind, dauert es ungefähr {p.hours === 1 ? 'eine Stunde' : `${p.hours} Stunden`}.</p>}
            {!asking ? <button onClick={() => setAsking(true)}>Verschicken …</button>
              : <div role="group" aria-label="Verschicken bestätigen">
                <p><strong>{mails(p.count)} an {persons(p.persons)} verschicken?</strong> Das lässt sich nicht zurücknehmen.</p>
                {kind === 'Information' && <label className="check"><input type="checkbox" autoFocus checked={noAds} onChange={e => setNoAds(e.target.checked)} />Diese Mail enthält keine Werbung</label>}
                <button autoFocus={kind === 'Advertising'} disabled={sending || (kind === 'Information' && !noAds)} onClick={() => send(async () => onSent(await api.post<CircularMail>(`${url}/${id}/send`, { count: p.count, previewHash: p.hash, noAdvertising: noAds })))}>
                  {sending ? 'Wird verschickt …' : `Ja, ${mails(p.count)} verschicken`}</button>
                <button className="secondary" disabled={sending} onClick={() => setAsking(false)}>Abbrechen</button>
              </div>}
          </>}
        <ErrorBox error={sendError} />
      </Card>
    </>
  )
}
