import { useState } from 'react'
import { api, date, eur } from '../api'
import ReasonForm from '../components/ReasonForm'

type Line = { bookingDate: string; amount: number; counterpartyName: string | null; remittanceInfo: string | null }
type NameMatch = Line & { transactionId: string; reference: string; member: string }
export type ImportResult = {
  read: number; new: number; duplicates: number; matched: number; unmatched: number; linked: number; skipped?: number
  byName: NameMatch[]; skippedClosed: number; closedYears: number[]; similar: Line[]
}

/** What an import did and what a person has to look at (UC-F-02). With similar lines nothing is stored yet and a person decides. */
export default function ImportSummary({ result: r, busy, onDecide, onChanged }: { result: ImportResult; busy: boolean; onDecide: (similar: 'Skip' | 'Import') => void; onChanged: () => void }) {
  const [undone, setUndone] = useState<string[]>([])
  if (r.similar.length > 0) return (
    <div className="notice" role="status">
      <p><strong>Noch nichts eingelesen: {r.similar.length === 1 ? 'Eine Buchung sieht' : `${r.similar.length} Buchungen sehen`} aus wie schon eingelesene.</strong></p>
      <p>Tag, Betrag und Name stimmen überein. Das passiert zum Beispiel, wenn du denselben Zeitraum einmal als CSV und einmal als CAMT.053 einliest.</p>
      <ul>{r.similar.slice(0, 20).map((l, i) => <li key={i}>{date(l.bookingDate)} {eur(l.amount)} {l.counterpartyName} <span className="muted">{l.remittanceInfo}</span></li>)}</ul>
      {r.similar.length > 20 && <p className="muted">und {r.similar.length - 20} weitere</p>}
      <div className="row">
        <button disabled={busy} onClick={() => onDecide('Skip')}>Diese auslassen, den Rest einlesen</button>
        <button className="secondary" disabled={busy} onClick={() => onDecide('Import')}>Alle einlesen, es sind andere Zahlungen</button>
      </div>
    </div>
  )
  return (
    <div role="status">
      <p className="ok">{r.read} Buchungen gelesen, {r.new} neu, {r.duplicates} schon bekannt, {r.matched} Gutschriften zugeordnet, {r.unmatched} noch ohne Zuordnung{r.unmatched > 0 && ' (siehe unten)'}{r.skipped ? `, ${r.skipped} Zeilen übersprungen` : ''}.</p>
      {r.linked > 0 && <p className="muted">{r.linked === 1 ? 'Eine Gutschrift gehört' : `${r.linked} Gutschriften gehören`} zu Überweisungen, die schon von Hand erfasst waren. Sie zählen nur einmal.</p>}
      {r.skippedClosed > 0 && <p className="warning">{r.skippedClosed === 1 ? 'Eine Buchung steht' : `${r.skippedClosed} Buchungen stehen`} nicht im Kassabuch, weil das Jahr schon abgeschlossen ist ({r.closedYears.join(', ')}).</p>}
      {r.byName.length > 0 && <>
        <p className="warning">Bitte prüfen: {r.byName.length === 1 ? 'Eine Gutschrift wurde' : `${r.byName.length} Gutschriften wurden`} nur nach Name und Betrag zugeordnet.</p>
        <ul className="plain">{r.byName.map(m => <li key={m.transactionId} className="choice">
          <div>{date(m.bookingDate)} {eur(m.amount)} von {m.counterpartyName ?? 'unbekannt'} <span className="muted">{m.remittanceInfo}</span><br />→ {m.member} ({m.reference})</div>
          {undone.includes(m.transactionId) ? <span className="muted">Zuordnung aufgehoben</span>
            : <ReasonForm label="Zuordnung aufheben" confirm="Zuordnung aufheben" onSubmit={reason => api.post(`/api/fees/bank-transactions/${m.transactionId}/unassign`, { reason })}
                onDone={() => { setUndone([...undone, m.transactionId]); onChanged() }} />}
        </li>)}</ul>
      </>}
    </div>
  )
}
