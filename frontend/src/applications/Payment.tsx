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
  const nothingOpen = open.membership + open.course === 0
  if (nothingOpen && !suggestions?.length) return <ErrorBox error={error} />

  return (
    <Card title="Zahlung">
      <dl className="facts">
        {a.reference && <><dt>Verwendungszweck</dt><dd>{a.reference}</dd></>}
        {open.membership > 0 && <><dt>Mitgliedsbeitrag {a.feeYear}</dt><dd>{eur(open.membership)} offen</dd></>}
        {open.course > 0 && <><dt>Kursgebühr {a.courseName}</dt><dd>{eur(open.course)} offen</dd></>}
        {a.status === 'Completed' && a.membershipFeePaidOn && <><dt>Mitgliedsbeitrag {a.feeYear}</dt><dd>bestätigt am {date(a.membershipFeePaidOn)}</dd></>}
        <dt>Gesamt offen</dt><dd><strong>{eur(open.membership + open.course)}</strong></dd>
      </dl>
      {/* Above the bank lines: they load later and would move the button and its form. */}
      {!nothingOpen && <button className="link" aria-pressed={chosen === 'manual'} onClick={() => setChosen('manual')}>Ohne Bankeingang bestätigen (bar oder Überweisung)</button>}
      {chosen === 'manual' && <ConfirmPayment a={a} open={open} transaction={null} onDone={onDone} onCancel={() => setChosen(null)} />}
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
      {chosen && chosen !== 'manual' && <ConfirmPayment key={chosen.transactionId} a={a} open={open} transaction={chosen} onDone={onDone} onCancel={() => setChosen(null)} />}
    </Card>
  )
}

type ConfirmProps = { a: Detail; open: { membership: number; course: number }; transaction: Suggestion | null; onDone: () => void; onCancel: () => void }

function ConfirmPayment({ a, open, transaction: t, onDone, onCancel }: ConfirmProps) {
  const received = t?.amount ?? open.membership + open.course
  // The server expects more than what is open when a transfer was confirmed before its bank line was imported.
  // Such a payment is only linked to the bank line now, with the amounts confirmed earlier.
  const confirmedBefore = t && a.status === 'Completed' ? t.amount - t.difference - open.course : 0
  const linking = toCents(confirmedBefore) > 0
  const onlyCourse = a.courseFeePaidOn != null && toCents(confirmedBefore) === toCents(a.courseFee)
  const showMembership = open.membership > 0 || linking
  const showCourse = open.course > 0 || (linking && a.courseName != null)
  // Proposed split: the membership first, because it makes the admission effective.
  const membershipPart = !showMembership || (linking && onlyCourse) ? 0
    : showCourse ? Math.min(received, a.membershipFee) : received
  const [kind, setKind] = useState<'Bank' | 'Cash'>(t ? 'Bank' : 'Cash')
  const [paidOn, setPaidOn] = useState(t?.bookingDate ?? today())
  const [membership, setMembership] = useState(formatAmount(membershipPart))
  const [course, setCourse] = useState(formatAmount(received - membershipPart))
  const [accountId, setAccountId] = useState('')
  const [note, setNote] = useState('')
  const [accounts] = useLoad(() => (t ? Promise.resolve([]) : api.get<Account[]>('/api/cash/accounts')), [t])
  const [run, error, busy] = useAction(onDone)

  const boxes = (accounts ?? []).filter(x => x.kind === 'Cash')
  const membershipFee = showMembership ? parseAmount(membership) : 0
  const courseFee = showCourse ? parseAmount(course) : 0
  const sum = membershipFee + courseFee
  const splitWrong = t != null && toCents(sum) !== toCents(t.amount)
  const membershipMissing = a.status === 'Accepted' && membershipFee === 0
  const valid = sum > 0 && !splitWrong && !membershipMissing
  const partDeviates = (paid: number, due: number) => paid > 0 && toCents(paid) !== toCents(due)
  const deviates = valid && (partDeviates(membershipFee, a.membershipFee) || partDeviates(courseFee, a.courseFee))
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
        {showMembership && <Field label={`Davon Mitgliedsbeitrag (€, vorgeschrieben ${formatAmount(a.membershipFee)})`}>
          <input inputMode="decimal" value={membership} aria-invalid={Number.isNaN(membershipFee)} onChange={e => setMembership(e.target.value)} /></Field>}
        {showCourse && <Field label={`Davon Kursgebühr (€, vorgeschrieben ${formatAmount(a.courseFee)})`}>
          <input inputMode="decimal" value={course} aria-invalid={Number.isNaN(courseFee)} onChange={e => setCourse(e.target.value)} /></Field>}
        {!t && cash && boxes.length > 1 && <Field label="Kassa *"><select required value={accountId} onChange={e => setAccountId(e.target.value)}>
          <option value="">Kassa wählen …</option>{boxes.map(x => <option key={x.id} value={x.id}>{x.name}</option>)}</select></Field>}
      </div>
      {!t && cash && accounts && boxes.length === 0 && <p className="error" role="alert">Es gibt keine Kassa. Bitte zuerst im Kassabuch eine Handkassa anlegen.</p>}
      {Number.isNaN(sum) && <p className="error" role="alert">Bitte gib die Beträge so ein: 30,00.</p>}
      {splitWrong && !Number.isNaN(sum) && <p className="error" role="alert">Die Aufteilung muss genau den eingegangenen Betrag ergeben: {eur(sum)} aufgeteilt, {eur(t.amount)} eingegangen.</p>}
      {membershipMissing && <p className="error" role="alert">Zuerst muss der Mitgliedsbeitrag bestätigt werden, die Kursgebühr kann danach folgen.</p>}
      {linking && <p>Diese Zahlung ist schon bestätigt. Hier verknüpfst du sie nur mit dem Bankeingang.</p>}
      {deviates && <p role="status">Der Betrag weicht ab. Bitte halte in der Notiz fest, warum du die Zahlung trotzdem bestätigst.</p>}
      <Field label={deviates ? 'Notiz *' : 'Notiz (optional)'}>
        <input required={deviates} maxLength={500} value={note} onChange={e => setNote(e.target.value)} />
      </Field>
      {a.status === 'Accepted' && valid && <p>Mit dem Bestätigen wird die Person ab heute Mitglied und bekommt die Willkommensmail.</p>}
      <ErrorBox error={error} />
      <div className="row">
        <button type="submit" disabled={busy || !valid || (!t && cash && boxes.length === 0)}>Zahlung bestätigen</button>
        <button type="button" className="secondary" disabled={busy} onClick={onCancel}>Abbrechen</button>
      </div>
    </form>
  )
}
