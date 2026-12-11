import { useEffect, useState } from 'react'
import { api, date, eur } from '../api'
import { Badge, ErrorBox, Field, useAction, useLoad } from '../ui'

export type CsvFormat = {
  name: string; delimiter: string; decimalSeparator: string; dateFormat: string; encoding: string; hasHeader: boolean; skipLines: number
  dateColumn: string; amountColumn: string; counterpartyNameColumn: string | null; ibanColumn: string | null
  referenceColumns: string[]; transactionIdColumn: string | null; debitCreditColumn: string | null; debitMarkers: string
}
type PreviewTx = { bookingDate: string; amount: number; counterpartyName: string | null; counterpartyIban: string | null; remittanceInfo: string | null; known: boolean }
type RowError = { line: number; message: string }
type Preview = { headers: string[]; rows: string[][]; transactions: PreviewTx[]; total: number; credits: number; known: number; errors: RowError[] }
type Result = { read: number; new: number; duplicates: number; matched: number; unmatched: number; skipped: number }

/** Bank CSV import (fallback to CAMT.053): choose a column mapping, check the preview, then import. */
export default function CsvImport({ onDone }: { onDone: () => void }) {
  const [formats] = useLoad(() => api.get<CsvFormat[]>('/api/fees/bank-import/csv-formats'))
  const [chosen, setFormat] = useState<CsvFormat | null>(null)
  const format = chosen ?? formats?.[0] ?? null
  const [file, setFile] = useState<File | null>(null)
  const [preview, setPreview] = useState<Preview | null>(null)
  const [skipInvalid, setSkipInvalid] = useState(false)
  const [inputKey, setInputKey] = useState(0)
  const [msg, setMsg] = useState<string | null>(null)
  const [run, error, busy] = useAction()

  const form = (f: CsvFormat) => {
    const fd = new FormData()
    fd.append('file', file!)
    fd.append('format', JSON.stringify(f))
    fd.append('skipInvalid', String(skipInvalid))
    return fd
  }

  // Preview again whenever the file or the mapping changes.
  useEffect(() => {
    if (!file || !format) return
    const t = setTimeout(() => run(async () => { setPreview(null); setPreview(await api.post<Preview>('/api/fees/bank-import/csv/preview', form(format))) }), 300)
    return () => clearTimeout(t)
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [file, format])

  const set = (patch: Partial<CsvFormat>) => { setMsg(null); setFormat({ ...format!, ...patch }) }
  const headers = preview?.headers ?? []
  const column = (label: string, value: string | null, onChange: (v: string | null) => void, required = false) => (
    <Field label={label}>
      {headers.length > 0
        ? <select value={value ?? ''} onChange={e => onChange(e.target.value || null)}>
            {!required && <option value="">– keine –</option>}
            {value && !headers.some(h => h.toLowerCase() === value.toLowerCase()) && <option value={value}>{value} (fehlt)</option>}
            {headers.map(h => <option key={h} value={h}>{h}</option>)}
          </select>
        : <input value={value ?? ''} placeholder="Spaltenname oder Nummer" onChange={e => onChange(e.target.value || null)} />}
    </Field>
  )

  if (!formats || !format) return null
  return (
    <>
      <div className="grid2">
        <Field label="Format">
          <select value={formats.findIndex(f => f.name === format.name)} onChange={e => { setMsg(null); setFormat(formats[+e.target.value] ?? format) }}>
            {formats.findIndex(f => f.name === format.name) < 0 && <option value={-1}>{format.name || 'angepasst'}</option>}
            {formats.map((f, i) => <option key={i} value={i}>{f.name}</option>)}
          </select>
        </Field>
        <Field label="CSV-Datei">
          <input key={inputKey} type="file" accept=".csv,.txt,text/csv" onChange={e => { setMsg(null); setFile(e.target.files?.[0] ?? null) }} />
        </Field>
      </div>

      <details>
        <summary>Spaltenzuordnung anpassen</summary>
        <div className="grid2">
          {column('Buchungsdatum', format.dateColumn, v => set({ dateColumn: v ?? '' }), true)}
          {column('Betrag', format.amountColumn, v => set({ amountColumn: v ?? '' }), true)}
          {column('Name Gegenpartei', format.counterpartyNameColumn, v => set({ counterpartyNameColumn: v }))}
          {column('IBAN Gegenpartei', format.ibanColumn, v => set({ ibanColumn: v }))}
          {column('Zahlungsreferenz', format.referenceColumns[0] ?? null, v => set({ referenceColumns: [v, format.referenceColumns[1]].filter((x): x is string => !!x) }))}
          {column('Verwendungszweck', format.referenceColumns[1] ?? null, v => set({ referenceColumns: [format.referenceColumns[0], v].filter((x): x is string => !!x) }))}
          {column('Transaktions-ID der Bank', format.transactionIdColumn, v => set({ transactionIdColumn: v }))}
          {column('Soll/Haben-Kennzeichen', format.debitCreditColumn, v => set({ debitCreditColumn: v }))}
          <Field label="Trennzeichen">
            <select value={format.delimiter} onChange={e => set({ delimiter: e.target.value })}>
              <option value=";">Semikolon ;</option><option value=",">Komma ,</option><option value="tab">Tabulator</option><option value="|">Senkrechter Strich |</option>
            </select>
          </Field>
          <Field label="Dezimaltrennzeichen">
            <select value={format.decimalSeparator} onChange={e => set({ decimalSeparator: e.target.value })}>
              <option value=",">Komma (1.234,56)</option><option value=".">Punkt (1,234.56)</option>
            </select>
          </Field>
          <Field label="Datumsformat"><input value={format.dateFormat} onChange={e => set({ dateFormat: e.target.value })} placeholder="dd.MM.yyyy" /></Field>
          <Field label="Zeichenkodierung">
            <select value={format.encoding} onChange={e => set({ encoding: e.target.value })}>
              <option value="windows-1252">Windows-1252 (ANSI)</option><option value="utf-8">UTF-8</option>
              <option value="iso-8859-15">ISO-8859-15</option><option value="iso-8859-1">ISO-8859-1</option>
            </select>
          </Field>
          <Field label="Zeilen vor der Kopfzeile überspringen"><input type="number" min={0} value={format.skipLines} onChange={e => set({ skipLines: Math.max(0, +e.target.value) })} /></Field>
        </div>
        <label className="check"><input type="checkbox" checked={format.hasHeader} onChange={e => set({ hasHeader: e.target.checked })} />Erste Zeile enthält Spaltennamen</label>
        <p className="muted">Ohne Transaktions-ID erkennt das Programm doppelte Buchungen an Datum, Betrag und Zeileninhalt.</p>
      </details>

      {preview && <>
        <p>{preview.total} Buchungen erkannt, davon {preview.credits} Gutschriften{preview.known > 0 && <>, {preview.known} bereits importiert</>}.</p>
        <table>
          <thead><tr><th>Datum</th><th>Betrag</th><th>Gegenpartei / Verwendungszweck</th><th></th></tr></thead>
          <tbody>{preview.transactions.map((t, i) => (
            <tr key={i}><td>{date(t.bookingDate)}</td><td className={t.amount < 0 ? 'neg' : ''}>{eur(t.amount)}</td>
              <td>{t.counterpartyName}<br /><span className="muted">{t.remittanceInfo}</span></td>
              <td>{t.known && <Badge>bekannt</Badge>}</td></tr>
          ))}</tbody>
        </table>
        {preview.total > preview.transactions.length && <p className="muted">Vorschau: erste {preview.transactions.length} von {preview.total} Buchungen.</p>}
        {preview.errors.length > 0 && <div className="error">
          {preview.errors.length} Zeile(n) nicht lesbar:
          <ul>{preview.errors.map(e => <li key={e.line}>Zeile {e.line}: {e.message}</li>)}</ul>
          <label className="check"><input type="checkbox" checked={skipInvalid} onChange={e => setSkipInvalid(e.target.checked)} />Diese Zeilen beim Import überspringen</label>
        </div>}
        <button disabled={busy || preview.total === 0 || (preview.errors.length > 0 && !skipInvalid)} onClick={() => run(async () => {
          const r = await api.post<Result>('/api/fees/bank-import/csv', form(format))
          setMsg(`${r.read} Buchungen gelesen, ${r.new} neu, ${r.duplicates} schon bekannt, ${r.matched} Beiträge zugeordnet, ${r.unmatched} Gutschriften offen`
            + (r.skipped ? `, ${r.skipped} Zeilen übersprungen.` : '.'))
          setPreview(null); setFile(null); setInputKey(k => k + 1)
          onDone()
        })}>Importieren</button>
      </>}
      {msg && <p className="ok">{msg}</p>}
      <ErrorBox error={error} />
    </>
  )
}
