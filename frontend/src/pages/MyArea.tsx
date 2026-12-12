import { useState } from 'react'
import { api, ApiError, date, eur, openFile } from '../api'
import { userManager } from '../auth'
import { declarationText, type DeclarationKind } from '../applications/model'
import { Badge, Card, ErrorBox, Field, useAction, useLoad } from '../ui'

type MyData = {
  id: string; number: number | null; firstName: string; lastName: string; email: string; phone: string | null; callSign: string | null
  birthDate: string | null; street: string | null; postalCode: string | null; city: string | null; type: string; status: string
  entryDate: string | null; exitDate: string | null; requestedEmail: string | null
}
type Me = { link: 'Pending' | 'Confirmed' | 'Rejected' | null; email: string | null; member: MyData | null }
type Claim = { id: string; year: number; amount: number; paidAmount: number; outstanding: number; dueDate: string; reference: string; status: string }
type Loan = { id: string; item: string; label: string; lentOn: string; dueOn: string; returnedOn: string | null; overdue: boolean }

/** Downloads a protected file under its server-side name. */
async function download(url: string) {
  const user = await userManager().getUser()
  const res = await fetch(url, { headers: user ? { Authorization: `Bearer ${user.access_token}` } : {} })
  if (!res.ok) throw new ApiError(`Fehler ${res.status}`)
  const name = /filename="?([^";]+)"?/.exec(res.headers.get('content-disposition') ?? '')?.[1] ?? 'datenauskunft.json'
  const a = document.createElement('a')
  a.href = URL.createObjectURL(await res.blob())
  a.download = name
  a.click()
  URL.revokeObjectURL(a.href)
}

export default function MyArea() {
  const [me, error, reload] = useLoad(() => api.get<Me>('/api/me'))
  const [run, actionError, busy] = useAction(reload)
  if (!me) return <ErrorBox error={error} />

  if (!me.member)
    return (
      <Card title="Mein Bereich">
        {me.link === 'Pending'
          ? <p>Deine Anfrage ist eingegangen. Sobald das Präsidium sie bestätigt, siehst du hier deine Daten, Beiträge und Ausleihen.</p>
          : <>
            <p>Um deine Mitgliedsdaten zu sehen, verknüpfe deinen Zugang mit deinem Mitgliedseintrag. Wir suchen den Eintrag über deine E-Mail-Adresse{me.email ? <> (<strong>{me.email}</strong>)</> : null}; das Präsidium bestätigt die Verknüpfung einmalig.</p>
            {me.link === 'Rejected' && <p className="muted">Eine frühere Anfrage wurde nicht bestätigt. Bei Fragen wende dich bitte an das Präsidium.</p>}
            <button disabled={busy} onClick={() => run(() => api.post('/api/me/link-request'))}>Verknüpfung anfragen</button>
          </>}
        <ErrorBox error={actionError} />
      </Card>
    )

  return (
    <>
      {/* Remount after saving so the form shows the stored values. */}
      <Contact key={[me.member.phone, me.member.street, me.member.postalCode, me.member.city, me.member.requestedEmail].join('|')} member={me.member} onSaved={reload} />
      <MyFees />
      <MyLoans />
      <MyDeclarations />
      <Card title="Datenauskunft">
        <p>Lade alle Daten herunter, die der Verein über dich gespeichert hat (Mitgliedsdaten, Verlauf, Beiträge, Zahlungen, Ausleihen, Einwilligungen, versendete E-Mails).</p>
        <button className="secondary" disabled={busy} onClick={() => run(() => download('/api/me/export'))}>Meine Daten herunterladen (JSON)</button>
        <ErrorBox error={actionError} />
      </Card>
    </>
  )
}

function Contact({ member, onSaved }: { member: MyData; onSaved: () => void }) {
  const initial = { phone: member.phone ?? '', street: member.street ?? '', postalCode: member.postalCode ?? '', city: member.city ?? '' }
  const [f, setF] = useState(initial)
  const [email, setEmail] = useState('')
  const [msg, setMsg] = useState<string | null>(null)
  const [run, error, busy] = useAction(onSaved)
  const changed = JSON.stringify(f) !== JSON.stringify(initial)

  return (
    <Card title={`${member.firstName} ${member.lastName}`}>
      <dl className="facts">
        {member.number != null && <><dt>Mitgliedsnummer</dt><dd>{member.number}</dd></>}
        <dt>Status</dt><dd><Badge tone={member.status === 'Active' ? 'ok' : 'neutral'}>{member.status === 'Active' ? (member.type === 'Ordinary' ? 'ordentliches Mitglied' : 'Fördermitglied') : 'ausgetreten'}</Badge></dd>
        {(member.status === 'Active' || member.status === 'Left') && <><dt>Eintritt</dt><dd>{date(member.entryDate) || 'unbekannt'}</dd></>}
        {member.exitDate && <><dt>Austritt</dt><dd>{date(member.exitDate)}</dd></>}
        {member.callSign && <><dt>Rufzeichen</dt><dd>{member.callSign}</dd></>}
        <dt>E-Mail</dt><dd>{member.email}</dd>
      </dl>
      <h3>Kontaktdaten</h3>
      <div className="grid2">
        <Field label="Telefon"><input type="tel" autoComplete="tel" value={f.phone} onChange={e => setF({ ...f, phone: e.target.value })} /></Field>
        <Field label="Straße"><input autoComplete="street-address" value={f.street} onChange={e => setF({ ...f, street: e.target.value })} /></Field>
        <Field label="PLZ"><input autoComplete="postal-code" inputMode="numeric" value={f.postalCode} onChange={e => setF({ ...f, postalCode: e.target.value })} /></Field>
        <Field label="Ort"><input autoComplete="address-level2" value={f.city} onChange={e => setF({ ...f, city: e.target.value })} /></Field>
      </div>
      <button disabled={busy || !changed} onClick={() => run(async () => { await api.put('/api/me/contact', f); setMsg('Kontaktdaten gespeichert.') })}>Speichern</button>
      <h3>E-Mail-Adresse ändern</h3>
      {member.requestedEmail
        ? <p className="muted">Änderung auf <strong>{member.requestedEmail}</strong> wartet auf Bestätigung durch das Präsidium.</p>
        : <>
          <p className="muted">Die E-Mail-Adresse verwenden wir für Vorschreibungen und Einladungen. Eine Änderung bestätigt das Präsidium. Deine Anmelde-Adresse änderst du zusätzlich in deinem Konto.</p>
          <div className="row">
            <input type="email" autoComplete="email" aria-label="Neue E-Mail-Adresse" placeholder="neue E-Mail-Adresse" value={email} onChange={e => setEmail(e.target.value)} />
            <button className="secondary" disabled={busy || !email.includes('@')} onClick={() => run(async () => {
              await api.post('/api/me/email-change', { email }); setEmail(''); setMsg('Änderung angefragt.')
            })}>Anfragen</button>
          </div>
        </>}
      {msg && <p className="ok">{msg}</p>}
      <ErrorBox error={error} />
    </Card>
  )
}

const claimStatus = (c: Claim): [string, 'ok' | 'warn' | 'bad' | 'neutral'] =>
  c.status === 'Paid' ? ['bezahlt', 'ok'] : c.status === 'Cancelled' ? ['storniert', 'neutral'] : new Date(c.dueDate) < new Date() ? ['überfällig', 'bad'] : ['offen', 'warn']

function MyFees() {
  const [claims, error] = useLoad(() => api.get<Claim[]>('/api/me/claims'))
  const [run, actionError] = useAction()
  return (
    <Card title="Mitgliedsbeiträge">
      <ErrorBox error={error ?? actionError} />
      {claims?.length === 0 && <p className="muted">Keine Beitragsvorschreibungen.</p>}
      <table><tbody>{(claims ?? []).map(c => {
        const [label, tone] = claimStatus(c)
        return (
          <tr key={c.id}>
            <td>{c.year}<br /><span className="muted">{c.reference}</span></td>
            <td>{eur(c.amount)}{c.status === 'Open' && c.outstanding !== c.amount && <><br /><span className="muted">offen {eur(c.outstanding)}</span></>}<br /><span className="muted">fällig {date(c.dueDate)}</span></td>
            <td><Badge tone={tone}>{label}</Badge></td>
            <td><button className="link" onClick={() => run(() => openFile(`/api/me/claims/${c.id}/notice.pdf`))}>PDF</button></td>
          </tr>
        )
      })}</tbody></table>
    </Card>
  )
}

function MyLoans() {
  const [loans, error] = useLoad(() => api.get<Loan[]>('/api/me/loans'))
  const current = (loans ?? []).filter(l => !l.returnedOn)
  const past = (loans ?? []).filter(l => l.returnedOn)
  return (
    <Card title="Ausleihen">
      <ErrorBox error={error} />
      {loans?.length === 0 && <p className="muted">Keine Ausleihen.</p>}
      <ul>{current.map(l => (
        <li key={l.id}>{l.item} <span className="muted">({l.label})</span> – Rückgabe bis {date(l.dueOn)} {l.overdue && <Badge tone="bad">überfällig</Badge>}</li>
      ))}</ul>
      {past.length > 0 && <ul>{past.map(l => <li key={l.id} className="muted">{l.item}: {date(l.lentOn)} bis {date(l.returnedOn)}</li>)}</ul>}
    </Card>
  )
}

type MyDeclaration = { id: string; kind: DeclarationKind; text: string; textVersion: string; givenAt: string; revokedAt: string | null }

/** Declarations from the application; only the photo consent can be revoked (Art. 7 GDPR). */
function MyDeclarations() {
  const [items, error, reload] = useLoad(() => api.get<MyDeclaration[]>('/api/me/declarations'))
  const [asking, setAsking] = useState<string | null>(null)
  const [run, actionError, busy] = useAction(() => { setAsking(null); reload() })
  return (
    <Card title="Erklärungen">
      <ErrorBox error={error ?? actionError} />
      {items?.length === 0 && <p className="muted">Keine Erklärungen gespeichert.</p>}
      {items?.map(d => (
        <div key={d.id} className="choice">
          <div>
            <strong>{declarationText[d.kind] ?? d.kind}</strong> {d.revokedAt && <Badge>widerrufen am {date(d.revokedAt)}</Badge>}
            <div>{d.text}</div>
            <div className="muted">Abgegeben am {date(d.givenAt)}, Textversion {d.textVersion}</div>
          </div>
          {d.kind === 'Photo' && !d.revokedAt && (asking === d.id
            ? <div role="group" aria-label="Widerruf bestätigen">
              <p>Möchtest du die Einwilligung wirklich widerrufen? Der Verein veröffentlicht dann keine neuen Fotos mehr, auf denen du zu sehen bist.</p>
              <button disabled={busy} autoFocus onClick={() => run(() => api.post(`/api/me/declarations/${d.id}/revoke`))}>Ja, widerrufen</button>
              <button className="secondary" disabled={busy} onClick={() => setAsking(null)}>Abbrechen</button>
            </div>
            : <button className="secondary" onClick={() => setAsking(d.id)}>Widerrufen</button>)}
        </div>
      ))}
    </Card>
  )
}
