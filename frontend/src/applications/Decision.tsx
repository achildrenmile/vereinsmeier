import { useState, type FormEvent } from 'react'
import { api, date, eur } from '../api'
import { ErrorBox, Field, useAction, useLoad } from '../ui'
import { formatAmount, parseAmount, toCents, type Detail } from './model'
import { typeLabel, type MemberType, type MemberTypeInfo } from '../memberTypes'

type Preview = {
  feeYear: number; membershipFee: number; courseFee: number; total: number; dueOn: string; reference: string
  subject: string; body: string; free: boolean
}

function MailFields({ to, subject, body, onChange }: { to: string; subject: string; body: string; onChange: (v: { subject: string; body: string }) => void }) {
  return (
    <>
      <p className="muted">Geht an {to}. Betreff und Text kannst du ändern.</p>
      <Field label="Betreff"><input required maxLength={200} value={subject} onChange={e => onChange({ subject: e.target.value, body })} /></Field>
      <Field label="Text"><textarea required rows={14} value={body} onChange={e => onChange({ subject, body: e.target.value })} /></Field>
    </>
  )
}

/**
 * Accept in two steps: first the conditions, then the mail the server prepared for exactly these conditions.
 * The conditions are locked in the second step, so the mail can never name another amount than the one stored.
 */
export function AcceptForm({ a, standardFee, onDone }: { a: Detail; standardFee: number; onDone: () => void }) {
  const [memberType, setMemberType] = useState<MemberType>(a.memberType ?? 'Supporting')
  // Honorary membership needs its own resolution; a type the general assembly decides about cannot be given here either.
  const [types] = useLoad(() => api.get<MemberTypeInfo[]>('/api/member-types'))
  const choices: MemberType[] = ['Supporting', ...(types?.some(t => t.type === 'Ordinary' && t.decidedBy === 'Praesidium') ? ['Ordinary' as const] : [])]
  const [proofUntil, setProofUntil] = useState(a.exemptionProofUntil ?? '')
  const [fee, setFee] = useState(formatAmount(standardFee))
  const [reason, setReason] = useState(a.courseFeeReason ?? '')
  const [preview, setPreview] = useState<Preview | null>(null)
  const [mail, setMail] = useState({ subject: '', body: '' })
  const [run, error, busy] = useAction()

  const course = a.courseName != null
  const courseFee = parseAmount(fee)
  const feeInvalid = course && (fee.trim() === '' || Number.isNaN(courseFee))
  const feeChanged = course && !feeInvalid && toCents(courseFee) !== toCents(standardFee)
  const conditions = {
    memberType,
    exemptionProofUntil: a.requiresProof ? proofUntil || null : null,
    courseFee: course ? courseFee : 0,
  }

  const showPreview = (e: FormEvent) => {
    e.preventDefault()
    if (feeInvalid) return
    run(async () => {
      const p = await api.post<Preview>(`/api/membership-applications/${a.id}/acceptance-preview`, conditions)
      setPreview(p)
      setMail({ subject: p.subject, body: p.body })
    })
  }
  const accept = (e: FormEvent) => {
    e.preventDefault()
    run(async () => {
      await api.post(`/api/membership-applications/${a.id}/accept`, { ...conditions, courseFeeReason: feeChanged ? reason.trim() : null, ...mail })
      onDone()
    })
  }

  return (
    <>
      <form onSubmit={showPreview}>
        <fieldset className="plain" disabled={preview != null || busy}>
          <div className="grid2">
            <Field label="Mitgliedsart"><select value={memberType} onChange={e => setMemberType(e.target.value as MemberType)}>
              {choices.map(t => <option key={t} value={t}>{typeLabel(t)}</option>)}</select></Field>
            {a.requiresProof && <Field label="Nachweis gültig bis *"><input type="date" required value={proofUntil} onChange={e => setProofUntil(e.target.value)} /></Field>}
            {course && <Field label={`Kursgebühr ${a.courseName} (€)`}>
              <input required inputMode="decimal" value={fee} aria-invalid={feeInvalid} onChange={e => setFee(e.target.value)} />
            </Field>}
          </div>
          {feeInvalid && <p className="error" role="alert">Bitte gib die Kursgebühr als Betrag ein, z. B. 50,00.</p>}
          {feeChanged && <Field label={`Grund für die geänderte Kursgebühr (vorgesehen: ${eur(standardFee)}) *`}>
            <input required pattern=".*\S.*" title="Bitte einen Grund eingeben" maxLength={500} value={reason} onChange={e => setReason(e.target.value)} />
          </Field>}
        </fieldset>
        {!preview && <button type="submit" disabled={busy || feeInvalid}>Weiter zur E-Mail</button>}
      </form>

      {preview && <form onSubmit={accept}>
        <dl className="facts">
          <dt>Mitgliedsbeitrag {preview.feeYear}</dt><dd>{eur(preview.membershipFee)}</dd>
          {course && <><dt>Kursgebühr</dt><dd>{eur(preview.courseFee)}</dd></>}
          <dt>Gesamt</dt><dd><strong>{eur(preview.total)}</strong></dd>
          {preview.total > 0 && <><dt>Zahlbar bis</dt><dd>{date(preview.dueOn)}</dd>{preview.reference && <><dt>Verwendungszweck</dt><dd>{preview.reference}</dd></>}</>}
        </dl>
        <p>{preview.free
          ? 'Die Mitgliedschaft ist kostenlos: Mit dem Annehmen wird die Person sofort Mitglied.'
          : 'Mitglied wird die Person erst, wenn der Mitgliedsbeitrag eingegangen ist und du die Zahlung bestätigst.'}</p>
        <MailFields to={a.email} {...mail} onChange={setMail} />
        <div className="row">
          <button type="submit" disabled={busy}>Annehmen und E-Mail senden</button>
          <button type="button" className="secondary" disabled={busy} onClick={() => setPreview(null)}>Angaben ändern</button>
        </div>
        <p className="muted">Wenn du die Angaben änderst, wird der Text neu erstellt.</p>
      </form>}
      <ErrorBox error={error} />
    </>
  )
}

/** Rejection with a mandatory internal note (UC-M-02a). */
export function RejectForm({ a, onDone }: { a: Detail; onDone: () => void }) {
  const [template, loadError] = useLoad(() => api.get<{ subject: string; body: string }>(`/api/membership-applications/${a.id}/rejection-preview`), [a.id])
  const [edited, setMail] = useState<{ subject: string; body: string } | null>(null)
  const [note, setNote] = useState('')
  const [run, error, busy] = useAction(onDone)
  const mail = edited ?? template
  if (!mail) return <ErrorBox error={loadError} />

  return (
    <form onSubmit={e => {
      e.preventDefault()
      run(() => api.post(`/api/membership-applications/${a.id}/reject`, { internalNote: note.trim(), subject: mail.subject, body: mail.body }))
    }}>
      <Field label="Interne Notiz * (sieht nur das Präsidium, steht nicht in der E-Mail)">
        <textarea required maxLength={2000} value={note} onChange={e => setNote(e.target.value)} />
      </Field>
      <MailFields to={a.email} {...mail} onChange={setMail} />
      <ErrorBox error={error} />
      <button type="submit" disabled={busy || !note.trim()}>Ablehnen und E-Mail senden</button>
    </form>
  )
}
