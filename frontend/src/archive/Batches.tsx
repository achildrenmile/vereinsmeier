import { useRef, useState } from 'react'
import { api, date } from '../api'
import { Badge, Card, ErrorBox, Field, useAction, useLoad } from '../ui'
import { base, scanStatusText, type Batch, type Overview, type Scan } from './model'

export function Batches({ overview, onChange }: { overview: Overview; onChange: () => void }) {
  const [name, setName] = useState('')
  const [open, setOpen] = useState<string | null>(null)
  const [run, error, busy] = useAction(onChange)
  const l = overview.limits
  return (
    <>
      <Card title="Neuer Stapel">
        <p className="muted">Ein Stapel ist ein Ordner oder ein Packen Scans. Erlaubt sind PDF, JPEG und PNG bis {Math.round(l.maxFileBytes / 1048576)} MB und {l.maxPagesPerScan} Seiten je Datei,
          höchstens {l.maxScansPerBatch} Dateien und {l.maxPagesPerBatch} Seiten je Stapel. Anträge und Schreiben enthalten Daten Dritter: Lege sie in eigene Scans, getrennt von Beschlüssen und Belegen. Ein gemischter Scan bleibt, solange eines seiner Dokumente aufbewahrt wird.
          {!l.textRecognition && ' Die Texterkennung ist ausgeschaltet: Nur PDFs mit Text werden vorgeschlagen, alles andere ist eine Frage.'}</p>
        <form onSubmit={e => { e.preventDefault(); void run(async () => { const b = await api.post<Batch>(`${base}/batches`, { name }); setName(''); setOpen(b.id) }) }}>
          <Field label="Name"><input value={name} maxLength={120} required placeholder="z. B. Ordner Beschlüsse 2015–2019" onChange={e => setName(e.target.value)} /></Field>
          <button disabled={busy}>Anlegen</button>
        </form>
        <ErrorBox error={error} />
      </Card>
      {overview.batches.map(b => <BatchCard key={b.id} batch={b} days={overview.openReminderDays} open={open === b.id} onToggle={() => setOpen(open === b.id ? null : b.id)} onChange={onChange} />)}
    </>
  )
}

function BatchCard({ batch: b, days, open, onToggle, onChange }: { batch: Batch; days: number; open: boolean; onToggle: () => void; onChange: () => void }) {
  const [run, error, busy] = useAction(onChange)
  return (
    <Card title={b.name} actions={<button className="secondary" aria-expanded={open} onClick={onToggle}>{open ? 'Schließen' : 'Öffnen'}</button>}>
      <p className="muted">{b.scans} Dateien{b.waiting > 0 && `, ${b.waiting} warten`}{b.failed > 0 && `, ${b.failed} nicht lesbar`}; {b.questions} Fragen, {b.toConfirm} zu bestätigen, {b.filed} abgelegt. Angelegt am {date(b.createdAt)} von {b.createdBy}.</p>
      {b.waitingTooLong > 0 && <p role="status"><Badge tone="warn">Wartet</Badge> {b.waitingTooLong} Unterlagen warten seit mehr als {days} Tagen auf eine Entscheidung. Es wird nichts ohne dich abgelegt oder gelöscht.</p>}
      {open && <BatchDetail batch={b} onChange={onChange} />}
      <ErrorBox error={error} />
      {open && <button className="link" disabled={busy} onClick={() => { if (confirm('Den Stapel mit allen noch nicht abgelegten Dateien löschen?')) void run(() => api.del(`${base}/batches/${b.id}`)) }}>Stapel löschen</button>}
    </Card>
  )
}

function BatchDetail({ batch, onChange }: { batch: Batch; onChange: () => void }) {
  const [data, error, reload] = useLoad(() => api.get<{ scans: Scan[] }>(`${base}/batches/${batch.id}`), [batch.scans, batch.waiting, batch.failed])
  const input = useRef<HTMLInputElement>(null)
  const [report, setReport] = useState<string[]>([])
  const [run, actionError, busy] = useAction(() => { reload(); onChange() })
  const upload = async (files: FileList) => {
    const lines: string[] = []
    for (const file of Array.from(files)) {
      const form = new FormData()
      form.append('file', file)
      try {
        const r = await api.post<{ duplicate: boolean }>(`${base}/batches/${batch.id}/scans`, form)
        lines.push(`${file.name}: ${r.duplicate ? 'war schon da' : 'hochgeladen'}`)
      } catch (e) {
        lines.push(`${file.name}: ${(e as Error).message}`)
      }
    }
    setReport(lines)
    if (input.current) input.current.value = ''
    reload(); onChange()
  }
  return (
    <>
      <Field label="Dateien hochladen"><input ref={input} type="file" multiple accept=".pdf,.jpg,.jpeg,.png,application/pdf,image/jpeg,image/png" disabled={busy} onChange={e => e.target.files && void upload(e.target.files)} /></Field>
      {report.length > 0 && <ul role="status">{report.map(l => <li key={l}>{l}</li>)}</ul>}
      <ErrorBox error={error ?? actionError} />
      <ul className="list">{(data?.scans ?? []).map(s => <li key={s.id}>
        <strong>{s.fileName}</strong> <Badge tone={s.status === 'Failed' ? 'bad' : s.status === 'Done' ? 'ok' : 'neutral'}>{scanStatusText[s.status]}</Badge>
        {s.failureText && <div className="muted">{s.failureText}</div>}
        {s.pageCount > 0 && <div className="muted">{s.pageCount} Seiten</div>}
        {s.notCuttable && <div role="alert" className="muted">{s.notCuttable}</div>}
        <div className="row">
          {s.status === 'Failed' && <button className="secondary" disabled={busy} onClick={() => void run(() => api.post(`${base}/scans/${s.id}/retry`))}>Noch einmal</button>}
          {s.canReread && <button className="secondary" disabled={busy} onClick={() => void run(() => api.post(`${base}/scans/${s.id}/reread`))}>Neu einlesen</button>}
          <button className="secondary" disabled={busy} onClick={() => { if (confirm('Datei entfernen?')) void run(() => api.del(`${base}/scans/${s.id}`)) }}>Entfernen</button>
        </div>
      </li>)}</ul>
    </>
  )
}
