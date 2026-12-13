import { useRef, useState } from 'react'
import { api, date } from '../api'
import { Badge, Card, ErrorBox, Field, useAction } from '../ui'
import { RecognitionCard, SourceImages } from './Images'
import { base, kindText, type Counts, type ImportPreview, type Kind, type Layout, type Overview, type Source } from './model'

const effectText = { New: ['neu', 'ok'], Updated: ['geändert', 'warn'], Unchanged: ['unverändert', 'neutral'], Done: ['schon abgeschlossen', 'neutral'] } as const

/** UC-T-01: sources and their import. */
export default function Sources({ overview, onChange }: { overview: Overview; onChange: () => void }) {
  const [kind, setKind] = useState<Kind>('MemberList')
  const [name, setName] = useState('')
  const [open, setOpen] = useState<string | null>(null)
  const [statusVersion, setStatusVersion] = useState(0)
  const [run, error, busy] = useAction(onChange)

  return (
    <>
      <Card title="Quelle hinzufügen">
        <p className="muted">Jede Liste ist eine eigene Quelle. Eine neuere Datei derselben Liste importierst du in die bestehende Quelle.</p>
        <form onSubmit={e => {
          e.preventDefault()
          void run(async () => { const { id } = await api.post<{ id: string }>(`${base}/sources`, { kind, name }); setName(''); setOpen(id) })
        }}>
          <div className="grid2">
            <Field label="Art"><select value={kind} onChange={e => setKind(e.target.value as Kind)}>
              {(Object.keys(kindText) as Kind[]).filter(k => k !== 'Completion').map(k => <option key={k} value={k}>{kindText[k]}</option>)}</select></Field>
            <Field label="Name"><input value={name} maxLength={100} required placeholder="z. B. Excel-Liste 2025" onChange={e => setName(e.target.value)} /></Field>
          </div>
          <button disabled={busy}>Hinzufügen</button>
        </form>
        <ErrorBox error={error} />
      </Card>
      {overview.sources.some(s => s.kind === 'MemberList' || s.kind === 'ApplicationForms') && <RecognitionCard onChange={() => setStatusVersion(v => v + 1)} />}
      {overview.sources.map(s => <SourceCard key={s.id} source={s} overview={overview} open={open === s.id} onToggle={() => setOpen(open === s.id ? null : s.id)} onChange={onChange} statusVersion={statusVersion} />)}
    </>
  )
}

function SourceCard({ source: s, overview, open, onToggle, onChange, statusVersion }: { source: Source; overview: Overview; open: boolean; onToggle: () => void; onChange: () => void; statusVersion: number }) {
  const [run, error, busy] = useAction(onChange)
  return (
    <Card title={s.name} actions={s.kind !== 'Completion' && <button className="secondary" aria-expanded={open} onClick={onToggle}>{open ? 'Schließen' : s.lastImportAt ? 'Neue Datei importieren' : 'Importieren'}</button>}>
      <p className="muted">
        {kindText[s.kind]}. {s.rows} Einträge{s.lastImportAt && `, zuletzt importiert am ${date(s.lastImportAt)} von ${s.lastImportBy}`}.
        {s.missing > 0 && ` ${s.missing} davon fehlen in der letzten Datei.`}
      </p>
      {open && (s.kind === 'BankStatement'
        ? <><BankImport source={s} overview={overview} onDone={onChange} /><h3>Oder als Datei</h3><FileImport source={s} overview={overview} onDone={onChange} /></>
        : <FileImport source={s} overview={overview} onDone={onChange} />)}
      {(s.kind === 'MemberList' || s.kind === 'ApplicationForms') && <SourceImages source={s} statusVersion={statusVersion} />}
      <button className="link" disabled={busy} onClick={() => {
        if (confirm(`Quelle „${s.name}“ mit allen Einträgen löschen? Personen, die nur hier vorkommen, verschwinden samt Notizen.`)) void run(() => api.del(`${base}/sources/${s.id}`))
      }}>Quelle löschen</button>
      <ErrorBox error={error} />
    </Card>
  )
}

function BankImport({ source, overview, onDone }: { source: Source; overview: Overview; onDone: () => void }) {
  const [from, setFrom] = useState('')
  const [to, setTo] = useState('')
  const [onlyFees, setOnlyFees] = useState(true)
  const [preview, setPreview] = useState<ImportPreview | null>(null)
  const [result, setResult] = useState<Counts | null>(null)
  const [run, error, busy] = useAction()
  const input = { from: from || null, to: to || null, amounts: onlyFees ? overview.feeAmounts : [] }
  const changed = () => { setPreview(null); setResult(null) }

  return (
    <>
      <p>Verwendet die Zahlungseingänge, die unter „Beiträge“ schon importiert und noch keinem Beitrag zugeordnet sind. Gespeichert werden Name, letzte Zahlung und Betrag, keine IBAN.</p>
      <div className="grid2">
        <Field label="Von"><input type="date" value={from} onChange={e => { setFrom(e.target.value); changed() }} /></Field>
        <Field label="Bis"><input type="date" value={to} onChange={e => { setTo(e.target.value); changed() }} /></Field>
      </div>
      <label className="check"><input type="checkbox" checked={onlyFees} onChange={e => { setOnlyFees(e.target.checked); changed() }} />
        Nur Beträge in Höhe eines Mitgliedsbeitrags ({overview.feeAmounts.map(a => a.toLocaleString('de-AT')).join(', ')} €)</label>
      <button className="secondary" disabled={busy} onClick={() => run(async () => { setResult(null); setPreview(await api.post(`${base}/sources/${source.id}/bank-preview`, input)) })}>Vorschau</button>
      {preview && <>
        <Summary counts={preview.counts} /><Rows preview={preview} overview={overview} />
        <button disabled={busy || preview.counts.rows === 0} onClick={() => run(async () => {
          const r = await api.post<{ counts: Counts }>(`${base}/sources/${source.id}/bank-import`, input); setPreview(null); setResult(r.counts); onDone()
        })}>Importieren</button>
      </>}
      {result && <div role="status"><p className="ok">Importiert.</p><Summary counts={result} /></div>}
      <ErrorBox error={error} />
    </>
  )
}

function FileImport({ source, overview, onDone }: { source: Source; overview: Overview; onDone: () => void }) {
  const [file, setFile] = useState<File | null>(null)
  const [preview, setPreview] = useState<ImportPreview | null>(null)
  const [layout, setLayout] = useState<Layout | null>(null)
  const [stale, setStale] = useState(false)
  const [result, setResult] = useState<{ counts: Counts; notes: string[] } | null>(null)
  const [run, error, busy] = useAction()
  const input = useRef<HTMLInputElement>(null)

  const form = (f: File, l: Layout | null) => {
    const data = new FormData()
    data.append('file', f)
    if (l) data.append('layout', JSON.stringify(l))
    return data
  }
  const load = (f: File, l: Layout | null) => run(async () => {
    const p = await api.post<ImportPreview>(`${base}/sources/${source.id}/preview`, form(f, l))
    setPreview(p); setLayout(p.layout); setStale(false)
  })
  const change = (l: Layout) => { setLayout(l); setStale(true) }
  // Another sheet or header row has other columns, so the mapping starts again.
  const reread = (o: Partial<NonNullable<Layout['file']>>) => file && layout && load(file, { columns: null, keyColumn: null, file: { ...layout.file!, ...o } })

  return (
    <>
      <label className="button secondary">{file ? 'Andere Datei wählen' : 'Datei wählen (.xlsx oder .csv, höchstens 5 MB)'}
        <input ref={input} type="file" hidden accept=".csv,.txt,.xlsx,.xlsm" onChange={e => {
          const f = e.target.files?.[0]
          e.target.value = ''
          if (f) { setFile(f); setPreview(null); setResult(null); void load(f, null) }
        }} /></label>
      {file && <p className="muted">{file.name}</p>}
      {busy && !preview && <p role="status">Datei wird gelesen …</p>}
      {preview && layout && <>
        <div className="grid3">
          {preview.sheets.length > 1 && <Field label="Tabellenblatt"><select value={layout.file?.sheet ?? ''} disabled={busy} onChange={e => reread({ sheet: e.target.value, headerRow: null })}>
            {preview.sheets.map(s => <option key={s}>{s}</option>)}</select></Field>}
          <Field label="Zeile mit den Überschriften (0: keine)"><input key={layout.file?.headerRow} type="number" min={0} max={50} defaultValue={layout.file?.headerRow ?? 1} disabled={busy}
            onBlur={e => { const n = Number(e.target.value); if (e.target.value !== '' && n !== layout.file?.headerRow) void reread({ headerRow: n }) }} /></Field>
          {preview.format === 'csv' && <>
            <Field label="Trennzeichen"><select value={layout.file?.delimiter ?? ';'} disabled={busy} onChange={e => reread({ delimiter: e.target.value, headerRow: null })}>
              <option value=";">Strichpunkt</option><option value=",">Beistrich</option><option value="tab">Tabulator</option><option value="|">Senkrechter Strich</option></select></Field>
            <Field label="Zeichensatz"><select value={layout.file?.encoding ?? 'utf-8'} disabled={busy} onChange={e => reread({ encoding: e.target.value, headerRow: null })}>
              {[...new Set(['utf-8', 'windows-1252', layout.file?.encoding ?? 'utf-8'])].map(x => <option key={x} value={x}>{x === 'utf-8' ? 'UTF-8' : x === 'windows-1252' ? 'Windows (ältere Excel-Dateien)' : x}</option>)}</select></Field>
          </>}
        </div>

        <h3>Spalten zuordnen</h3>
        <p className="muted">Was du nicht zuordnest, wird nicht gespeichert.</p>
        {preview.hiddenColumns.length > 0 && <p className="notice-line">Nicht angeboten, weil der Inhalt nach Passwörtern aussieht: {preview.hiddenColumns.join(', ')}</p>}
        {preview.forgotten.length > 0 && <p className="notice-line">Beim letzten Mal zugeordnet, fehlt aber in dieser Datei: {preview.forgotten.join(', ')}</p>}
        {preview.columns.map(c => (
          <div key={c.name} className="choice">
            <div><strong>{c.name}</strong><div className="muted">{c.samples.join(' · ') || 'leer'}</div></div>
            <select className="map" aria-label={`Feld für ${c.name}`} value={layout.columns?.[c.name] ?? ''} onChange={e => {
              const columns = { ...layout.columns }
              if (e.target.value) columns[c.name] = e.target.value
              else delete columns[c.name]
              change({ ...layout, columns })
            }}>
              <option value="">nicht übernehmen</option>
              {overview.fields.map(f => <option key={f.key} value={f.key} disabled={Object.entries(layout.columns ?? {}).some(([k, v]) => v === f.key && k !== c.name)}>{f.label}</option>)}
            </select>
          </div>
        ))}
        <Field label="Eindeutige Spalte, an der die App eine Zeile wiedererkennt"><select value={layout.keyColumn ?? ''} onChange={e => change({ ...layout, keyColumn: e.target.value || null })}>
          <option value="">automatisch (Login oder Name)</option>{preview.columns.map(c => <option key={c.name}>{c.name}</option>)}</select></Field>

        {stale ? <button className="secondary" disabled={busy} onClick={() => file && load(file, layout)}>Vorschau aktualisieren</button> : <>
          <h3>Vorschau</h3>
          <Summary counts={preview.counts} />
          <Notes notes={preview.notes} />
          <Rows preview={preview} overview={overview} />
          <button disabled={busy || preview.counts.rows === 0} onClick={() => run(async () => {
            const r = await api.post<{ counts: Counts; notes: string[] }>(`${base}/sources/${source.id}/import`, form(file!, layout))
            setPreview(null); setFile(null); setResult(r); onDone()
          })}>{busy ? 'Wird importiert …' : `${preview.counts.rows} Einträge importieren`}</button>
        </>}
      </>}
      {result && <div role="status"><p className="ok">Importiert.</p><Summary counts={result.counts} /><Notes notes={result.notes} /></div>}
      <ErrorBox error={error} />
    </>
  )
}

const Summary = ({ counts: c }: { counts: Counts }) => (
  <p>{[`${c.new} neu`, `${c.updated} geändert`, `${c.unchanged} unverändert`, c.done > 0 && `${c.done} schon abgeschlossen (bleiben abgeschlossen)`].filter(Boolean).join(', ')}.
    {c.missing > 0 && ` ${c.missing} bekannte Einträge fehlen in dieser Datei. Sie bleiben erhalten und werden gekennzeichnet.`}</p>
)

const Notes = ({ notes }: { notes: string[] }) => notes.length === 0 ? null
  : <details><summary>{notes.length} {notes.length === 1 ? 'Hinweis' : 'Hinweise'}</summary><ul>{notes.map((n, i) => <li key={i}>{n}</li>)}</ul></details>

function Rows({ preview, overview }: { preview: ImportPreview; overview: Overview }) {
  const label = (f: string) => overview.fields.find(x => x.key === f)?.label ?? f
  return (
    <>
      {preview.rows.map(r => (
        <div key={r.line} className="choice">
          <div>{r.values.map((v, i) => <span key={v.field}>{i > 0 && ', '}<span className="muted">{label(v.field)}:</span> {v.value}</span>)}</div>
          <Badge tone={effectText[r.effect][1]}>{effectText[r.effect][0]}</Badge>
        </div>
      ))}
      {preview.counts.rows > preview.rows.length && <p className="muted">… und {preview.counts.rows - preview.rows.length} weitere</p>}
    </>
  )
}
