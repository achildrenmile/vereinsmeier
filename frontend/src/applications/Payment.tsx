import { useState, type FormEvent } from 'react'
import { api, date, eur, today } from '../api'
import { Badge, Card, ErrorBox, Field, useAction, useLoad } from '../ui'
import { formatAmount, openFees, parseAmount, toCents, type Detail } from './model'

type Suggestion = {
  transactionId: string; bookingDate: string; amount: number; counterpartyName: string | null; remittanceInfo: string | null
  byReference: boolean; difference: number
}
type Account = { id: string; name: string; kind: string }

/** Confirmation of the first membership fee and the course fee (UC-M-02, M-09). A person decides about every payment. */
export default function Payment({ a, onDone }: { a: Detail; onDone: () => void }) {
  const open = openFees(a)
  const [suggestions, error] = useLoad(() => api.get<Suggestion[]>(`/api/membership-applications/${a.id}/payment-suggestions`), [a.id])
  const [chosen, setChosen] = useState<Suggestion | 'manual' | null>(null)

  return (
    <Card title="Zahlung">
      <dl className="facts">
        {a.reference && <><dt>Verwendungszweck</dt><dd>{a.reference}</dd></>}
        {open.membership > 0 && <><dt>Mitgliedsbeitrag {a.feeYear}</dt><dd>{eur(open.membership)} offen</dd></>}
        {open.course > 0 && <><dt>Kursbeitrag {a.courseName}</dt><dd>{eur(open.course)} offen</dd></>}
        <dt>Gesamt offen</dt><dd><strong>{eur(open.membership + open.course)}</strong></dd>
      </dl>
      <h3>Passende Bankeingänge</h3>
      <ErrorBox error={error} />
      {suggestions?.length === 0 && <p className="muted">Noch kein passender Eingang. Neue Zahlungen erscheinen nach dem nächsten Kontoauszug-Import.</p>}
      {suggestions?.map(s => (
        <div key={s.transactionId} className="choice">
          <div>
            <strong>{eur(s.amount)}</strong> am {date(s.bookingDate)} von {s.counterpartyName ?? 'unbekannt'}
            <div className="muted">{s.remittanceInfo}</div>
            <Badge tone={s.byReference ? 'ok' : 'neutral'}>{s.byReference ? 'Verwendungszweck passt' : 'ohne Verwendungszweck'}</Badge>{' '}
            <Badge tone={toCents(s.difference) === 0 ? 'ok' : 'warn'}>
              {toCents(s.difference) === 0 ? 'Betrag passt genau' : `${eur(Math.abs(s.difference))} zu ${s.difference > 0 ? 'viel' : 'wenig'}`}
            </Badge>
          </div>
          <button className="secondary" aria-pressed={chosen === s} onClick={() => setChosen(s)}>Auswählen</button>
        </div>
      ))}
      <button className="link" aria-pressed={chosen === 'manual'} onClick={() => setChosen('manual')}>Ohne Bankeingang bestätigen (bar oder Überweisung)</button>
      {chosen && <ConfirmPayment key={chosen === 'manual' ? 'manual' : chosen.transactionId} a={a} open={open}
        transaction={chosen === 'manual' ? null : chosen} onDone={onDone} onCancel={() => setChosen(null)} />}
    </Card>
  )
}

type ConfirmProps = { a: Detail; open: { membership: number; course: number }; transaction: Suggestion | null; onDone: () => void; onCancel: () => void }

function ConfirmPayment({ a, open, transaction: t, onDone, onCancel }: ConfirmProps) {
  // Proposed split: the membership first, because it makes the admission effective.
  const received = t?.amount ?? open.membership + open.course
  const membershipPart = open.course === 0 && open.membership > 0 ? received : Math.min(received, open.membership)
  const [kind, setKind] = useState<'Bank' | 'Cash'>(t ? 'Bank' : 'Cash')
  const [paidOn, setPaidOn] = useState(t?.bookingDate ?? today())
  const [membership, setMembership] = useState(formatAmount(membershipPart))
  const [course, setCourse] = useState(formatAmount(received - membershipPart))
  const [accountId, setAccountId] = useState('')
  const [note, setNote] = useState('')
  const [accounts] = useLoad(() => (t ? Promise.resolve([]) : api.get<Account[]>('/api/cash/accounts')), [t])
  const [run, error, busy] = useAction(onDone)

  const boxes = (accounts ?? []).filter(x => x.kind === 'Cash')
  const membershipFee = open.membership > 0 ? parseAmount(membership) : 0
  const courseFee = open.course > 0 ? parseAmount(course) : 0
  const sum = membershipFee + courseFee
  const valid = sum > 0
  const partDeviates = (paid: number, due: number) => paid > 0 && toCents(paid) !== toCents(due)
  const deviates = valid && (partDeviates(membershipFee, open.membership) || partDeviates(courseFee, open.course) || (t != null && toCents(sum) !== toCents(t.amount)))
  const cash = kind === 'Cash'

  const submit = (e: FormEvent) => {
    e.preventDefault()
    run(() => api.post(`/api/membership-applications/${a.id}/confirm-payment`, {
      transactionId: t?.transactionId ?? null, kind, paidOn, membershipFee, courseFee,
      accountId: cash ? accountId || null : null, note: note.trim() || null,
    }))
  }

  return (
    <form onSubmit={submit}>
      <h3>{t ? `Eingang vom ${date(t.bookingDate)} über ${eur(t.amount)} bestätigen` : 'Zahlung ohne Bankeingang bestätigen'}</h3>
      <div className="grid2">
        {!t && <>
          <Field label="Art"><select value={kind} onChange={e => setKind(e.target.value as 'Bank' | 'Cash')}>
            <option value="Cash">Barzahlung (Kassa)</option><option value="Bank">Überweisung ohne Kontoauszug</option></select></Field>
          <Field label="Bezahlt am"><input type="date" required max={today()} value={paidOn} onChange={e => setPaidOn(e.target.value)} /></Field>
        </>}
        {open.membership > 0 && <Field label={`Davon Mitgliedsbeitrag (€, offen ${formatAmount(open.membership)})`}>
          <input inputMode="decimal" value={membership} aria-invalid={Number.isNaN(membershipFee)} onChange={e => setMembership(e.target.value)} /></Field>}
        {open.course > 0 && <Field label={`Davon Kursbeitrag (€, offen ${formatAmount(open.course)})`}>
          <input inputMode="decimal" value={course} aria-invalid={Number.isNaN(courseFee)} onChange={e => setCourse(e.target.value)} /></Field>}
        {!t && cash && boxes.length > 1 && <Field label="Kassa *"><select required value={accountId} onChange={e => setAccountId(e.target.value)}>
          <option value="">Kassa wählen …</option>{boxes.map(x => <option key={x.id} value={x.id}>{x.name}</option>)}</select></Field>}
      </div>
      {!t && cash && accounts && boxes.length === 0 && <p className="error" role="alert">Es gibt keine Kassa. Bitte zuerst im Kassabuch eine Handkassa anlegen.</p>}
      {Number.isNaN(sum) && <p className="error" role="alert">Bitte gib die Beträge so ein: 30,00.</p>}
      {deviates && <p role="status">Der Betrag weicht ab{t && toCents(sum) !== toCents(t.amount) ? `: ${eur(sum)} aufgeteilt, ${eur(t.amount)} eingegangen` : ''}. Bitte halte in der Notiz fest, warum du die Zahlung trotzdem bestätigst.</p>}
      <Field label={deviates ? 'Notiz *' : 'Notiz (optional)'}>
        <input required={deviates} maxLength={500} value={note} onChange={e => setNote(e.target.value)} />
      </Field>
      {a.status === 'Accepted' && valid && <p>{membershipFee > 0
        ? 'Mit dem Bestätigen wird die Person ab heute Mitglied und bekommt die Willkommensmail.'
        : 'Damit ist nur der Kursbeitrag bezahlt. Mitglied wird die Person erst mit dem Mitgliedsbeitrag.'}</p>}
      <ErrorBox error={error} />
      <div className="row">
        <button type="submit" disabled={busy || !valid || (!t && cash && boxes.length === 0)}>Zahlung bestätigen</button>
        <button type="button" className="secondary" disabled={busy} onClick={onCancel}>Abbrechen</button>
      </div>
    </form>
  )
}
