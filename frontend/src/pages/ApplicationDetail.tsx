import { useState } from 'react'
import { Link, useParams, useSearchParams } from 'react-router-dom'
import { api, date, eur, openFile, publicRequest } from '../api'
import { AcceptForm, RejectForm } from '../applications/Decision'
import { declarationText, openFees, statusText, type ApplicationForm, type Detail } from '../applications/model'
import Payment from '../applications/Payment'
import { Badge, Card, ErrorBox, Field, useAction, useLoad } from '../ui'

const when = (d: string) => new Date(d).toLocaleString('de-AT', { dateStyle: 'medium', timeStyle: 'short' })

export default function ApplicationDetail() {
  const { id = '' } = useParams()
  return <View key={id} id={id} />
}

function View({ id }: { id: string }) {
  const [a, error, reload] = useLoad(() => api.get<Detail>(`/api/membership-applications/${encodeURIComponent(id)}`))
  const [form, formError] = useLoad(() => publicRequest<ApplicationForm>('GET', '/api/applications/form'))
  // Decision links from mails carry ?aktion=…; it only opens the section.
  const [params, setParams] = useSearchParams()
  const [msg, setMsg] = useState<string | null>(null)
  const [run, fileError] = useAction()
  const back = <p><Link className="tap" to="/antraege">Zurück zu den Anträgen</Link></p>
  if (!a) return <>{back}<ErrorBox error={error} /></>

  const action = params.get('aktion')
  const choose = (value: string | null) => setParams(value ? { aktion: value } : {}, { replace: true })
  const finished = (text: string) => { setMsg(text); choose(null); reload() }
  const open = openFees(a)
  const [label, tone] = statusText[a.status] ?? [a.status, 'neutral']
  // The fee of the open course may have changed since the application.
  const standardFee = form?.course && form.course.name === a.courseName ? form.course.fee : a.courseFee
  const decided = ['Accepted', 'Completed', 'Rejected', 'Lapsed'].includes(a.status)

  return (
    <>
      {back}
      <div role="status">{msg && <p className="ok">{msg}</p>}</div>
      <Card title={`${a.firstName} ${a.lastName}`} actions={<Badge tone={tone}>{label}</Badge>}>
        <dl className="facts">
          <dt>Geboren am</dt><dd>{date(a.birthDate)} ({a.age} Jahre)</dd>
          {a.callSign && <><dt>Rufzeichen</dt><dd>{a.callSign}</dd></>}
          <dt>E-Mail</dt><dd>{a.email}</dd>
          <dt>Telefon</dt><dd>{a.phone}</dd>
          <dt>Adresse</dt><dd>{a.street}, {a.postalCode} {a.city}</dd>
          <dt>Beitragskategorie</dt><dd>{form?.feeCategories.find(c => c.key === a.feeCategory)?.label ?? a.feeCategory}{a.requiresProof && (a.hasProof ? ', Nachweis hochgeladen' : ', Nachweis fehlt')}</dd>
          {a.courseName && <><dt>Kurs</dt><dd>{a.courseName}, {eur(a.courseFee)}{a.courseFeeReason && ` (${a.courseFeeReason})`}{a.courseFeePaidOn && `, bezahlt am ${date(a.courseFeePaidOn)}`}</dd></>}
          {a.guardianName && <><dt>Erziehungsberechtigt</dt><dd>{a.guardianName}{a.guardianEmail && `, ${a.guardianEmail}`}{a.guardianConfirmedAt ? `, bestätigt am ${when(a.guardianConfirmedAt)}` : !a.paper && ', noch nicht bestätigt'}</dd></>}
          <dt>Eingelangt</dt><dd>{when(a.submittedAt)}{a.paper && ' (Papierantrag)'}</dd>
          {!a.paper && <><dt>E-Mail bestätigt</dt><dd>{a.confirmedAt ? when(a.confirmedAt) : 'noch nicht'}</dd></>}
          {a.decidedAt && <><dt>Entschieden</dt><dd>{when(a.decidedAt)}{a.decidedBy && ` von ${a.decidedBy}`}{a.frameworkResolution && `, Grundlage ${a.frameworkResolution}`}</dd></>}
          {a.membershipFeePaidOn && <><dt>Mitgliedsbeitrag bezahlt</dt><dd>{date(a.membershipFeePaidOn)}</dd></>}
          {a.internalNote && <><dt>Interne Notiz (nur Präsidium)</dt><dd>{a.internalNote}</dd></>}
        </dl>
        <div className="row">
          <button className="secondary" onClick={() => run(() => openFile(`/api/membership-applications/${a.id}/application.pdf`))}>Antrag als PDF</button>
          {a.hasProof && <button className="secondary" onClick={() => run(() => openFile(`/api/membership-applications/${a.id}/proof`))}>Nachweis ansehen</button>}
        </div>
        <ErrorBox error={fileError ?? error} />

        {a.household.length > 0 && <>
          <h3>Weitere Personen im Haushalt</h3>
          <ul>{a.household.map((p, i) => (
            <li key={p.id ?? i}>{p.firstName} {p.lastName}, geboren am {date(p.birthDate)}{[p.callSign, p.email, p.phone].filter(Boolean).map(x => `, ${x}`)}</li>
          ))}</ul>
          {a.householdHints.map(h => <p key={h} className="warning">{h}</p>)}
        </>}
        <h3>Erklärungen</h3>
        <ul>{a.declarations.map(d => (
          <li key={d.kind}><strong>{declarationText[d.kind] ?? d.kind}:</strong> {d.text} <span className="muted">(Textversion {d.textVersion}, {when(d.givenAt)})</span></li>
        ))}</ul>
        {!a.declarations.some(d => d.kind === 'Photo') && <p className="muted">Keine Einwilligung zur Veröffentlichung von Fotos.</p>}
      </Card>

      {a.status === 'Unconfirmed' && <Card title="Entscheidung">
        <p>Der Antrag ist noch nicht bestätigt. Entscheiden kannst du, sobald die E-Mail-Adresse{a.guardianName && ' und die erziehungsberechtigte Person'} bestätigt ist.</p>
        <p className="muted">Die Person muss dafür den Link in der E-Mail anklicken, die sie nach dem Absenden bekommen hat.{a.guardianName && ' Auch die erziehungsberechtigte Person muss den Link in ihrer E-Mail anklicken.'} Bis dahin kannst du hier nichts tun. Kommt die E-Mail nicht an, bitte die Person, auch im Spam-Ordner nachzusehen.</p>
      </Card>}
      {decided && action && <p role="status">Über diesen Antrag ist schon entschieden: {label}.</p>}
      {a.status === 'Applied' && <Card title="Entscheidung">
        <div className="row">
          <button className={action === 'annehmen' ? '' : 'secondary'} aria-expanded={action === 'annehmen'} onClick={() => choose('annehmen')}>Annehmen …</button>
          <button className={action === 'ablehnen' ? '' : 'secondary'} aria-expanded={action === 'ablehnen'} onClick={() => choose('ablehnen')}>Ablehnen …</button>
        </div>
        {action === 'annehmen' && (form || formError) && <><h3>Antrag annehmen</h3><AcceptForm a={a} standardFee={standardFee} onDone={() => finished('Antrag angenommen, die E-Mail ist unterwegs.')} /></>}
        {action === 'ablehnen' && <><h3>Antrag ablehnen</h3><RejectForm a={a} onDone={() => finished('Antrag abgelehnt, die E-Mail ist unterwegs.')} /></>}
      </Card>}
      {(a.status === 'Accepted' || a.status === 'Completed') && <Payment key={`${open.membership}|${open.course}`} a={a} onDone={() => finished('Zahlung bestätigt.')} />}
      {a.status === 'Accepted' && <CloseCard id={a.id} onDone={() => finished('Antrag geschlossen, die E-Mail ist unterwegs.')} />}
      {a.status === 'Completed' && <p><Link className="tap" to="/onboarding">Zur Onboarding-Checkliste</Link></p>}
    </>
  )
}

/** Closes an accepted application without a payment; the second step asks for the reason. */
function CloseCard({ id, onDone }: { id: string; onDone: () => void }) {
  const [asking, setAsking] = useState(false)
  const [note, setNote] = useState('')
  const [run, error, busy] = useAction(onDone)

  return (
    <Card title="Antrag schließen">
      <p>Wenn die Person doch nicht Mitglied wird, kannst du den Antrag schließen, solange keine Zahlung bestätigt ist.</p>
      {!asking && <button className="secondary" onClick={() => setAsking(true)}>Antrag schließen …</button>}
      {asking && <form onSubmit={e => {
        e.preventDefault()
        run(() => api.post(`/api/membership-applications/${id}/close`, { internalNote: note.trim() }))
      }}>
        <p>Die Zusage gilt dann nicht mehr, und die Person bekommt eine E-Mail. Das lässt sich nicht rückgängig machen.</p>
        <Field label="Interne Notiz * (sieht nur das Präsidium, steht nicht in der E-Mail)">
          <textarea required autoFocus maxLength={2000} value={note} onChange={e => setNote(e.target.value)} />
        </Field>
        <ErrorBox error={error} />
        <div className="row">
          <button type="submit" disabled={busy || !note.trim()}>Endgültig schließen und E-Mail senden</button>
          <button type="button" className="secondary" disabled={busy} onClick={() => setAsking(false)}>Abbrechen</button>
        </div>
      </form>}
    </Card>
  )
}
