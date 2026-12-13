import { useState } from 'react'
import { api, date, eur, today } from '../api'
import { Badge, Card, ErrorBox, Field, useAction, useLoad } from '../ui'

type Choice = { key: string; label: string; amount: number; requiresProof: boolean; problem: string | null; warnings: string[] }
type Change = { at: string; by: string; from: string; to: string; fromProofUntil: string | null; toProofUntil: string | null; reason: string }
type Data = { category: string; label: string; proofUntil: string | null; chargedToday: string; paidById: string | null; paidBy: string | null; canChange: boolean; choices: Choice[]; history: Change[] }
type Expiring = { memberId: string; number: number | null; name: string; category: string; until: string | null; expired: boolean; chargedInstead: string }

/** Fee category and proof of a member: change with a reason, effective from the next fee run (UC-M-03). */
export default function FeeCategory({ memberId, onChanged }: { memberId: string; onChanged: () => void }) {
  const [data, loadError, reload] = useLoad(() => api.get<Data>(`/api/members/${memberId}/fee-category`), [memberId])
  const [form, setForm] = useState<{ category: string; proof: string; reason: string } | null>(null)
  const [confirmed, setConfirmed] = useState(false)
  const [run, error, busy] = useAction(() => { setForm(null); setConfirmed(false); reload(); onChanged() })
  if (!data) return <ErrorBox error={loadError} />
  const choice = data.choices.find(c => c.key === form?.category)
  const warnings = choice && choice.key !== data.category ? choice.warnings : []
  const unchanged = !!choice && choice.key === data.category && (!choice.requiresProof || form?.proof === (data.proofUntil ?? ''))

  return (
    <>
      <h3 id="beitragskategorie">Beitragskategorie</h3>
      <dl className="facts">
        <dt>Kategorie</dt><dd>{data.label}</dd>
        {data.proofUntil && <><dt>Nachweis gültig bis</dt><dd>{date(data.proofUntil)}</dd></>}
        {data.paidBy && <><dt>Beitrag zahlt</dt><dd>{data.paidBy}</dd></>}
      </dl>
      {data.canChange && data.chargedToday !== data.label && <p className="warning">Derzeit würde „{data.chargedToday}“ vorgeschrieben, weil die Altersgrenze überschritten ist oder der Nachweis fehlt oder abgelaufen ist.</p>}
      {data.paidById && <p className="muted">Die Kategorie wird bei der Person geändert, die für den Haushalt zahlt.</p>}
      {data.canChange && !form && <button className="secondary" onClick={() => setForm({ category: data.category, proof: data.proofUntil ?? '', reason: '' })}>Kategorie oder Nachweis ändern</button>}
      {form && <form onSubmit={e => {
        e.preventDefault()
        void run(() => api.post(`/api/members/${memberId}/fee-category`, {
          category: form.category, proofUntil: choice?.requiresProof ? form.proof || null : null, reason: form.reason, confirmWarnings: confirmed,
        }))
      }}>
        <div className="grid2">
          <Field label="Neue Kategorie"><select value={form.category} onChange={e => { setForm({ ...form, category: e.target.value }); setConfirmed(false) }}>
            {!choice && <option value={form.category}>bitte wählen</option>}
            {data.choices.map(c => <option key={c.key} value={c.key}>{c.label} ({eur(c.amount)})</option>)}</select></Field>
          {choice?.requiresProof && <Field label="Nachweis gültig bis"><input type="date" required min={today()} value={form.proof} onChange={e => setForm({ ...form, proof: e.target.value })} /></Field>}
        </div>
        <Field label="Begründung"><input required maxLength={500} value={form.reason} onChange={e => setForm({ ...form, reason: e.target.value })} /></Field>
        {choice?.problem && <p className="warning">{choice.problem}</p>}
        {warnings.map(w => <p key={w} className="warning">{w}</p>)}
        {warnings.length > 0 && <label className="check"><input type="checkbox" checked={confirmed} onChange={e => setConfirmed(e.target.checked)} />Ich habe die Hinweise gelesen und möchte die Kategorie trotzdem ändern.</label>}
        <p className="muted">Gilt ab dem nächsten Beitragslauf. Bestehende Forderungen bleiben unverändert.</p>
        <div className="row">
          <button disabled={busy || !choice || !!choice.problem || unchanged || !form.reason.trim() || (warnings.length > 0 && !confirmed)}>Änderung speichern</button>
          <button type="button" className="link" onClick={() => setForm(null)}>Abbrechen</button>
        </div>
      </form>}
      <ErrorBox error={error ?? loadError} />
      {data.history.length > 0 && <>
        <h3>Verlauf Beitragskategorie</h3>
        <ul className="plain">{data.history.map(h => <li key={h.at}>
          {date(h.at)}: {h.from === h.to ? h.to : `${h.from} → ${h.to}`}{h.toProofUntil && `, Nachweis bis ${date(h.toProofUntil)}`}
          <br /><span className="muted">{h.reason} ({h.by})</span></li>)}</ul>
      </>}
    </>
  )
}

/** Proofs that are missing, expired or about to expire; each leads to the member. */
export function ExpiringProofs({ version, onOpen }: { version: number; onOpen: (memberId: string) => void }) {
  const [list, error] = useLoad(() => api.get<Expiring[]>('/api/members/expiring-proofs'), [version])
  if (error) return <ErrorBox error={error} />
  if (!list || list.length === 0) return null
  return (
    <Card title="Nachweise prüfen">
      <p className="muted">Ohne gültigen Nachweis wird beim nächsten Beitragslauf die andere Kategorie vorgeschrieben.</p>
      <ul className="plain">{list.map(p => (
        <li key={p.memberId} className="choice">
          <div>{p.name} <span className="muted">{p.category}, sonst {p.chargedInstead}</span>{' '}
            <Badge tone={p.until && !p.expired ? 'warn' : 'bad'}>{!p.until ? 'Datum fehlt' : p.expired ? `abgelaufen am ${date(p.until)}` : `gültig bis ${date(p.until)}`}</Badge></div>
          <button className="secondary" onClick={() => onOpen(p.memberId)}>Öffnen</button>
        </li>))}</ul>
    </Card>
  )
}
