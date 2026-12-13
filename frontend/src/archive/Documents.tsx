import { useState } from 'react'
import { api, date, openFile } from '../api'
import type { Member } from '../pages/Members'
import { Badge, Card, ErrorBox, Field, useAction, useLoad } from '../ui'
import { base, pages, typeText, types, type Doc } from './model'

/** A document that waits for a person: the suggestion with its reasons, the scan next to it, and the form to file it (UC-T-06). */
export function Pending({ doc: d, members, onChange }: { doc: Doc; members: Member[]; onChange: () => void }) {
  const [f, setF] = useState({
    type: d.status === 'Question' ? '' : d.suggestedType, date: d.suggestedDate ?? '', title: d.suggestedTitle ?? '', persons: d.suggestedPersons.map(p => p.id),
    body: 'Praesidium', originalNumber: '', amount: '', supplier: '', category: '',
  })
  const [page, setPage] = useState(String(Math.min(d.lastPage, d.firstPage + 1)))
  const [run, error, busy] = useAction(onChange)
  const body = {
    type: f.type || null, date: f.date || null, title: f.title, personIds: f.persons,
    ...(f.type === 'Resolution' && { body: f.body, originalNumber: f.originalNumber || null }),
    ...(f.type === 'Receipt' && { amount: f.amount === '' ? null : Number(f.amount.replace(',', '.')), supplier: f.supplier, category: f.category || null }),
  }
  return (
    <Card title={`${d.scanName}, ${pages(d)}`} actions={<button className="secondary" onClick={() => void run(() => openFile(`${base}/scans/${d.scanId}/file`))}>Scan ansehen</button>}>
      {d.status === 'Question'
        ? <p role="status"><Badge tone="warn">Frage</Badge> {d.unclearText} Bitte entscheide selbst.</p>
        : <p className="muted"><Badge tone="ok">Vorschlag</Badge> {typeText[d.suggestedType]}{d.reasons.length > 0 && `, erkannt an: ${d.reasons.join(', ')}`}. Bitte prüfen und bestätigen.</p>}
      {d.otherDocuments > 0 && <p className="muted">Dieser Scan enthält noch {d.otherDocuments} weitere Dokumente. Er bleibt, solange eines davon aufbewahrt wird.</p>}
      <div className="grid2">
        <Field label="Art"><select value={f.type} onChange={e => setF({ ...f, type: e.target.value })}>
          <option value="">– bitte wählen –</option>{types.map(t => <option key={t} value={t}>{typeText[t]}</option>)}</select></Field>
        <Field label={f.type === 'Resolution' ? 'Datum des Beschlusses (Original)' : 'Datum'}><input type="date" value={f.date} onChange={e => setF({ ...f, date: e.target.value })} /></Field>
      </div>
      <Field label="Titel"><input value={f.title} maxLength={200} onChange={e => setF({ ...f, title: e.target.value })} /></Field>
      {f.type === 'Resolution' && <div className="grid2">
        <Field label="Wer hat beschlossen?"><select value={f.body} onChange={e => setF({ ...f, body: e.target.value })}>
          <option value="Praesidium">Präsidium</option><option value="GeneralAssembly">Generalversammlung</option></select></Field>
        <Field label="Nummer auf dem Papier (optional)"><input value={f.originalNumber} maxLength={30} onChange={e => setF({ ...f, originalNumber: e.target.value })} /></Field>
        <p className="muted">Der Beschluss kommt mit seinem Originaldatum ins Register, als „übernommen“, mit einer eigenen Nummer.</p>
      </div>}
      {f.type === 'Receipt' && <div className="grid2">
        <Field label="Betrag in Euro"><input inputMode="decimal" value={f.amount} onChange={e => setF({ ...f, amount: e.target.value })} /></Field>
        <Field label="Lieferant"><input value={f.supplier} maxLength={200} onChange={e => setF({ ...f, supplier: e.target.value })} /></Field>
        <p className="muted">Ist das Jahr des Belegs abgeschlossen, wird der Beleg abgelegt, ohne neu zu buchen. Sonst geht er in den Belegeingang.</p>
      </div>}
      <Field label="Verknüpfte Personen (optional)"><select multiple size={4} value={f.persons} onChange={e => setF({ ...f, persons: [...e.target.selectedOptions].map(o => o.value) })}>
        {members.map(m => <option key={m.id} value={m.id}>{m.firstName} {m.lastName}</option>)}</select></Field>
      <ErrorBox error={error} />
      <div className="row">
        <button disabled={busy || !f.type || !f.title} onClick={() => void run(() => api.post(`${base}/documents/${d.id}/file`, body))}>Ablegen</button>
        <button className="secondary" disabled={busy} onClick={() => { if (confirm('Nichts davon ablegen? Sobald alle Unterlagen dieser Datei entschieden sind, werden verworfene Seiten endgültig aus der gespeicherten Datei entfernt. Das lässt sich nicht rückgängig machen.')) void run(() => api.post(`${base}/documents/${d.id}/discard`)) }}>Verwerfen</button>
        <button className="secondary" disabled={busy} onClick={() => void run(() => api.post(`${base}/documents/${d.id}/join`))}>Mit der nächsten verbinden</button>
        {d.lastPage > d.firstPage && <>
          <Field label="Teilen ab Seite"><input type="number" min={d.firstPage + 1} max={d.lastPage} value={page} onChange={e => setPage(e.target.value)} style={{ maxWidth: '6rem' }} /></Field>
          <button className="secondary" disabled={busy} onClick={() => void run(() => api.post(`${base}/documents/${d.id}/split`, { page: Number(page) }))}>Teilen</button></>}
      </div>
    </Card>
  )
}

export function PendingList({ status, onChange }: { status: 'Question' | 'Suggested'; onChange: () => void }) {
  const [list, error, reload] = useLoad(() => api.get<Doc[]>(status === 'Question' ? `${base}/questions` : `${base}/documents?status=Suggested`), [status])
  const [members] = useLoad(() => api.get<Member[]>('/api/members'))
  const changed = () => { reload(); onChange() }
  return (
    <>
      <ErrorBox error={error} />
      {list && list.length === 0 && <Card><p className="muted">{status === 'Question' ? 'Keine offenen Fragen.' : 'Nichts zu bestätigen.'}</p></Card>}
      {(list ?? []).map(d => <Pending key={d.id} doc={d} members={members ?? []} onChange={changed} />)}
    </>
  )
}

export function Filed({ onChange }: { onChange: () => void }) {
  const [f, setF] = useState({ type: '', year: '', text: '' })
  const qs = new URLSearchParams({ status: 'Filed', ...(f.type && { type: f.type }), ...(f.year && { year: f.year }), ...(f.text && { text: f.text }) }).toString()
  const [list, error, reload] = useLoad(() => api.get<Doc[]>(`${base}/documents?${qs}`), [qs])
  const [run, actionError, busy] = useAction(() => { reload(); onChange() })
  return (
    <Card title="Abgelegt">
      <div className="row">
        <Field label="Art"><select value={f.type} onChange={e => setF({ ...f, type: e.target.value })}><option value="">alle</option>{types.map(t => <option key={t} value={t}>{typeText[t]}</option>)}</select></Field>
        <Field label="Jahr"><input type="number" value={f.year} onChange={e => setF({ ...f, year: e.target.value })} style={{ maxWidth: '6rem' }} /></Field>
        <Field label="Titel enthält"><input value={f.text} onChange={e => setF({ ...f, text: e.target.value })} /></Field>
      </div>
      <ErrorBox error={error ?? actionError} />
      <ul className="list">{(list ?? []).map(d => <li key={d.id}>
        <strong>{d.title}</strong> <Badge>{typeText[d.type ?? 'Other']}</Badge>{d.resolutionLabel && <> <Badge tone="neutral">{d.resolutionLabel}</Badge></>}
        <div className="muted">{d.date ? `${date(d.date)}, ` : ''}{d.scanName}, {pages(d)}</div>
        <div className="muted">Aufbewahrung: {d.retainUntil ? <>bis {date(d.retainUntil)}{d.retentionDue && <> <Badge tone="warn">fällig</Badge></>}</> : 'dauerhaft'}</div>
        {d.removalPending && <div role="status"><Badge tone="bad">Offen</Badge> Die Seiten dieser Unterlage müssen noch aus dem Scan entfernt werden (Person anonymisiert).</div>}
        {d.otherDocuments > 0 && <div className="muted">Der Scan bleibt, solange eines seiner {d.otherDocuments + 1} Dokumente aufbewahrt wird.</div>}
        <div className="row">
          <button className="secondary" onClick={() => void run(() => openFile(`${base}/scans/${d.scanId}/file`))}>Scan ansehen</button>
          {d.removalPending && <button className="secondary" disabled={busy} onClick={() => { if (confirm('Den ganzen Scan mit allen seinen Unterlagen endgültig löschen?')) void run(() => api.del(`${base}/scans/${d.scanId}?withDocuments=true`)) }}>Scan samt Unterlagen löschen</button>}
          {d.retentionDue && !d.resolutionId && !d.receiptId && <button className="secondary" disabled={busy} onClick={() => { if (confirm('Diese Unterlage endgültig löschen?')) void run(() => api.del(`${base}/documents/${d.id}`)) }}>Löschen</button>}
        </div>
      </li>)}</ul>
      {list && list.length === 0 && <p className="muted">Nichts gefunden.</p>}
    </Card>
  )
}
