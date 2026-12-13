import { useState } from 'react'
import { api, date } from '../api'
import { Badge, Card, ErrorBox, useAction, useLoad } from '../ui'

type Candidate = { id: string; number: number | null; name: string; status: string; entryDate: string | null }
type Pending = {
  id: string; username: string; email: string; status: 'Pending' | 'Confirmed'; requestedAt: string; memberId: string | null
  requestedEmail: string | null; emailChangeRequestedAt: string | null; candidates: Candidate[]
}
type Retention = {
  memberId: string; number: number | null; name: string; status: string; referenceDate: string | null; dueOn: string
  action: 'personal' | 'financial' | 'auditor'; due: boolean; records: number; blockedBy: string | null
}

/** Präsidium: confirm account links and email changes; preview of the GDPR retention job. */
export default function AccountLinks() {
  const [pending, error, reload] = useLoad(() => api.get<Pending[]>('/api/account-links/pending'))
  const [preview, previewError] = useLoad(() => api.get<Retention[]>('/api/retention/preview?days=30'))
  const [run, actionError, busy] = useAction(reload)
  const links = (pending ?? []).filter(p => p.status === 'Pending')
  const emails = (pending ?? []).filter(p => p.status === 'Confirmed' && p.requestedEmail)

  return (
    <>
      <Card title="Zugänge: Anfragen bestätigen">
        <ErrorBox error={error ?? actionError} />
        {pending && links.length === 0 && <p className="muted">Keine offenen Anfragen.</p>}
        {links.map(p => <LinkRequest key={p.id} p={p} busy={busy} run={run} />)}
      </Card>
      {emails.length > 0 && (
        <Card title="E-Mail-Änderungen">
          <table><tbody>{emails.map(p => (
            <tr key={p.id}>
              <td className="wrap">{p.candidates[0]?.name}<br /><span className="muted">{p.email} → <strong>{p.requestedEmail}</strong></span></td>
              <td className="row">
                <button disabled={busy} onClick={() => run(() => api.post(`/api/account-links/${p.id}/email-change/confirm`))}>Bestätigen</button>
                <button className="secondary" disabled={busy} onClick={() => run(() => api.post(`/api/account-links/${p.id}/email-change/reject`))}>Ablehnen</button>
              </td>
            </tr>))}</tbody></table>
        </Card>
      )}
      <Card title="DSGVO: Löschfristen">
        <p className="muted">Der tägliche Lauf anonymisiert ehemalige Mitglieder und externe Rechnungsprüfer/innen nach Ablauf der Aufbewahrungsfrist. Beiträge und Buchungen bleiben erhalten; Zahlername, IBAN und Verwendungszweck werden erst nach der Aufbewahrungsfrist der BAO (7 Jahre) entfernt. Angezeigt: heute fällig und in den nächsten 30 Tagen.</p>
        <ErrorBox error={previewError} />
        {preview?.length === 0 && <p className="muted">Nichts zu anonymisieren.</p>}
        <table><tbody>{(preview ?? []).map(r => (
          <tr key={r.memberId + r.action}>
            <td className="wrap">{r.number != null ? `${r.number} ` : ''}{r.name}<br /><span className="muted">{r.status === 'Rejected' ? 'abgelehnt' : r.action === 'auditor' ? 'Rechnungsprüfung (extern) endete am' : 'ausgetreten'} {date(r.referenceDate)}</span></td>
            <td className="wrap">{r.action !== 'financial' ? 'Personen\u00addaten' : `Zahlungsdaten (${r.records})`}<br /><span className="muted">ab {date(r.dueOn)}</span></td>
            <td>{r.blockedBy ? <Badge tone="bad">{r.blockedBy}</Badge> : r.due ? <Badge tone="warn">heute</Badge> : <Badge>demnächst</Badge>}</td>
          </tr>))}</tbody></table>
      </Card>
    </>
  )
}

function LinkRequest({ p, busy, run }: { p: Pending; busy: boolean; run: (fn: () => Promise<unknown>) => Promise<void> }) {
  const [memberId, setMemberId] = useState(p.memberId ?? '')
  return (
    <div className="card">
      <p><strong>{p.username}</strong> <span className="muted">({p.email}, {date(p.requestedAt)})</span></p>
      {p.candidates.length === 0
        ? <p className="muted">Kein passender Mitgliedseintrag mehr vorhanden.</p>
        : <select value={memberId} onChange={e => setMemberId(e.target.value)}>
          <option value="">Mitglied wählen …</option>
          {p.candidates.map(c => <option key={c.id} value={c.id}>{c.number ?? '–'} {c.name} ({c.status === 'Active' ? 'aktiv' : 'ausgetreten'})</option>)}
        </select>}
      <div className="row">
        <button disabled={busy || !memberId} onClick={() => run(() => api.post(`/api/account-links/${p.id}/confirm`, { memberId }))}>Bestätigen</button>
        <button className="secondary" disabled={busy} onClick={() => run(() => api.post(`/api/account-links/${p.id}/reject`))}>Ablehnen</button>
      </div>
    </div>
  )
}
