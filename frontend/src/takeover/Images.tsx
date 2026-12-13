import { useEffect, useState } from 'react'
import { Link } from 'react-router-dom'
import { api, date, imageUrl } from '../api'
import { Badge, Card, ErrorBox, Field, useAction, useLoad } from '../ui'
import { base, jobText, recognisedFields, type ImageJob, type RecognisedRow, type RecognitionStatus, type Source } from './model'

const labels: Record<string, string> = {
  FirstName: 'Vorname', LastName: 'Nachname', Email: 'E-Mail', Phone: 'Telefon', CallSign: 'Rufzeichen', BirthDate: 'Geburtsdatum', Street: 'Straße', PostalCode: 'PLZ', City: 'Ort', EntryDate: 'Eintritt',
}
const key = (f: string) => f[0].toLowerCase() + f.slice(1) as keyof RecognisedRow
type Row = Record<string, string>
const empty = (): Row => Object.fromEntries(recognisedFields.map(f => [f, '']))
const fromResult = (r: RecognisedRow): Row => Object.fromEntries(recognisedFields.map(f => [f, r[key(f)] ?? '']))

/** UC-T-05 status of the optional recognition: where pictures would go, what is missing, and the switch. */
export function RecognitionCard({ onChange }: { onChange: () => void }) {
  const [status, error, reload] = useLoad(() => api.get<RecognitionStatus>('/api/recognition'))
  const [run, actionError, busy] = useAction(() => { reload(); onChange() })
  if (!status) return <ErrorBox error={error} />
  return (
    <Card title="Bilder lesen lassen (KI, optional)">
      <p>Fotos von Papierlisten und Formularen kannst du von Hand abtippen oder von einem KI-Dienst als Vorschlag lesen lassen. Tabellen und Dateien (Excel, CSV) liest die App immer selbst und sendet sie nie.</p>
      <p><strong>Zustand: </strong><Badge tone={status.active ? 'ok' : 'neutral'}>{status.active ? 'an' : 'aus'}</Badge>{' '}
        Schlüssel auf dem Server: <strong>{status.keyConfigured ? 'eingerichtet' : 'nicht eingerichtet'}</strong></p>
      {!status.active && status.missing.length > 0 && <><p className="muted">Damit die Erkennung angeboten wird, fehlt noch:</p>
        <ul className="muted">{status.missing.map(m => <li key={m}>{m.replace(/\.$/, '')}</li>)}</ul>
        <p className="muted">Den Eintrag und die Freigabe machst du unter <Link to="/datenschutz">Datenschutz</Link>, Dienstleister.</p></>}
      <p className="muted">Ziel: {status.provider}, {status.country}, Server {status.host}, Modell {status.model}. Heute {status.usage.imagesToday} von {status.usage.dailyImageLimit} Bildern, in diesem Monat {status.usage.costThisMonth.toLocaleString('de-AT', { maximumFractionDigits: 4 })} von {status.usage.monthlyCostLimit.toLocaleString('de-AT')} US-Dollar.</p>
      {status.enabled
        ? <button className="secondary" disabled={busy} onClick={() => void run(() => api.put('/api/recognition/enabled', { enabled: false }))}>Ausschalten</button>
        : <button disabled={busy || status.missingToSwitchOn.length > 0} onClick={() => void run(() => api.put('/api/recognition/enabled', { enabled: true }))}>Einschalten</button>}
      <ErrorBox error={actionError} />
    </Card>
  )
}

/** The pictures of one source: shown, optionally released one by one or as a marked batch, and entered by a person. */
export function SourceImages({ source, statusVersion }: { source: Source; statusVersion: number }) {
  const [jobs, error, reload] = useLoad(() => api.get<ImageJob[]>(`${base}/sources/${source.id}/images`), [source.id])
  const [status, , reloadStatus] = useLoad(() => api.get<RecognitionStatus>('/api/recognition'), [statusVersion])
  const [marked, setMarked] = useState<string[]>([])
  const [seen, setSeen] = useState(false)
  const [open, setOpen] = useState<string | null>(null)
  const [message, setMessage] = useState<string | null>(null)
  const [run, actionError, busy] = useAction(() => { reload(); reloadStatus() })

  // While pictures wait or are read, the list is refreshed.
  const waiting = jobs?.some(j => j.status === 'Released' || j.status === 'Sending')
  useEffect(() => {
    if (!waiting) return
    const t = setInterval(reload, 3000)
    return () => clearInterval(t)
  }, [waiting, reload])

  const upload = (files: FileList | null) => files && run(async () => {
    for (const f of Array.from(files)) {
      const d = new FormData()
      d.append('file', f)
      await api.post(`${base}/sources/${source.id}/images`, d)
    }
  })
  const releasable = (jobs ?? []).filter(j => j.status === 'Uploaded' || j.status === 'Failed')
  const toggle = (id: string) => setMarked(m => m.includes(id) ? m.filter(x => x !== id) : [...m, id])
  const release = () => run(async () => {
    const results = await api.post<{ id: string; released: boolean; reason: string | null }[]>(`${base}/images/release`, { ids: marked, destination: status!.destination })
    const failed = results.filter(r => !r.released)
    setMessage(failed.length ? `${results.length - failed.length} freigegeben. Nicht freigegeben: ${failed.map(f => f.reason).join('; ')}.` : `${results.length} Bild${results.length === 1 ? '' : 'er'} freigegeben. Die Bilder werden gleich gesendet.`)
    setMarked([]); setSeen(false)
  })

  return (
    <div>
      <h3>Fotos und Scans</h3>
      <p className="muted">Fotos von Papierlisten und Formularen (JPEG oder PNG, höchstens 10 MB). Die App verkleinert sie und entfernt Ort, Kamera und andere Zusatzangaben. Hier siehst du das Bild so, wie es gesendet würde. Gesendet wird nichts, solange du es nicht freigibst.</p>
      <label className="button secondary">Bilder wählen<input type="file" hidden multiple accept="image/jpeg,image/png,application/pdf" disabled={busy}
        onChange={e => { void upload(e.target.files); e.target.value = '' }} /></label>
      <ErrorBox error={error ?? actionError} />
      {message && <p role="status">{message}</p>}
      {jobs?.length === 0 && <p className="muted">Noch keine Bilder.</p>}
      {jobs?.map((j, i) => <ImageRow key={j.id} job={j} number={i + 1} open={open === j.id} marked={marked.includes(j.id)} canMark={releasable.includes(j) && !!status?.active}
        onMark={() => toggle(j.id)} onOpen={() => setOpen(open === j.id ? null : j.id)} onChange={() => { reload(); reloadStatus() }} />)}
      {status?.active && releasable.length > 0 && <div className="panel">
        <h4>Zum Lesen freigeben</h4>
        <p>Markiere die Bilder, die gelesen werden sollen. <strong>Nur diese Bilder</strong> werden gesendet, an <strong>{status.provider} ({status.country})</strong>, Server <strong>{status.host}</strong>, Modell <strong>{status.model}</strong>.
          Mitgesendet wird nichts anderes: keine Namen, keine Dateinamen, keine Kennungen. Was auf dem Bild steht, geht aber an den Dienst. Der Dienst darf es zur Verarbeitung für den Verein verwenden; Aufbewahrung und Löschung beim Anbieter stehen im Eintrag unter Datenschutz, Dienstleister.</p>
        <p className="muted">Das Ergebnis ist nur ein Vorschlag. Du prüfst und bestätigst ihn selbst; erst dann wird etwas übernommen.</p>
        <label className="check"><input type="checkbox" checked={seen} onChange={e => setSeen(e.target.checked)} />Ich habe gelesen, wohin die Bilder gehen.</label>
        <button disabled={busy || !seen || marked.length === 0} onClick={() => void release()}>{marked.length} markierte{marked.length === 1 ? 's Bild' : ' Bilder'} freigeben und lesen lassen</button>
      </div>}
    </div>
  )
}

function ImageRow({ job: j, number, open, marked, canMark, onMark, onOpen, onChange }: {
  job: ImageJob; number: number; open: boolean; marked: boolean; canMark: boolean; onMark: () => void; onOpen: () => void; onChange: () => void
}) {
  const [run, error, busy] = useAction(onChange)
  const [text, tone] = jobText[j.status]
  const queued = j.status === 'Released' || j.status === 'Sending'
  return (
    <div className="image-row">
      <div className="choice">
        <div>
          {canMark && <label className="check"><input type="checkbox" checked={marked} onChange={onMark} aria-label={`Bild ${number} markieren`} /><strong>Bild {number}</strong></label>}
          {!canMark && <strong>Bild {number}</strong>} <Badge tone={tone}>{text}</Badge>
          <div className="muted">hochgeladen am {date(j.uploadedAt)} von {j.uploadedBy}{j.releasedAt && `, freigegeben von ${j.releasedBy}`}</div>
          {j.failureText && <div className="notice-line" role="status">{j.failureText}</div>}
        </div>
        <div>
          {queued && <button className="secondary" disabled={busy || j.status === 'Sending'} onClick={() => void run(() => api.post(`${base}/images/${j.id}/withdraw`))}>Freigabe zurückziehen</button>}
          {!queued && j.status !== 'Confirmed' && <button className="secondary" aria-expanded={open} onClick={onOpen}>{open ? 'Schließen' : j.result ? 'Vorschlag prüfen' : 'Von Hand eintragen'}</button>}
          {!queued && <button className="link" disabled={busy} onClick={() => { if (confirm('Dieses Bild löschen?')) void run(() => api.del(`${base}/images/${j.id}`)) }}>Löschen</button>}
        </div>
      </div>
      <ErrorBox error={error} />
      {open && <Enter job={j} onDone={onChange} />}
    </div>
  )
}

/** The picture next to the values: suggested ones are only the starting point of what the person types or confirms. */
function Enter({ job: j, onDone }: { job: ImageJob; onDone: () => void }) {
  const [url, setUrl] = useState<string | null>(null)
  const [imgError, setImgError] = useState<string | null>(null)
  const [rows, setRows] = useState<Row[]>(() => j.result?.rows.length ? j.result.rows.map(fromResult) : [empty()])
  const [run, error, busy] = useAction(onDone)
  useEffect(() => {
    let u: string | null = null, alive = true
    imageUrl(`${base}/images/${j.id}/file`).then(x => { if (alive) { u = x; setUrl(x) } else URL.revokeObjectURL(x) }).catch(e => setImgError(String(e.message ?? e)))
    return () => { alive = false; if (u) URL.revokeObjectURL(u) }
  }, [j.id])
  const set = (i: number, f: string, v: string) => setRows(rows.map((r, k) => k === i ? { ...r, [f]: v } : r))
  const filled = rows.filter(r => Object.values(r).some(v => v.trim()))
  return (
    <div className="enter">
      <div className="enter-image">
        {url ? <a href={url} target="_blank" rel="noopener noreferrer"><img src={url} alt="Das hochgeladene Bild der Liste" /></a> : <p className="muted">{imgError ?? 'Bild wird geladen …'}</p>}
      </div>
      <div className="enter-values">
        {j.result
          ? <p className="notice-line" role="status">Vorschlag des Dienstes. Prüfe jede Zeile mit dem Bild und korrigiere, was nicht stimmt. {j.result.illegible && <strong>Teile des Bildes waren nicht lesbar. </strong>}Übernommen wird nur, was du bestätigst.</p>
          : <p className="muted">Trag die Personen vom Bild ein. Leere Felder bleiben leer.</p>}
        {rows.map((r, i) => (
          <fieldset key={i} className="plain person-entry">
            <legend className="muted">Person {i + 1}</legend>
            <div className="grid2">
              {recognisedFields.map(f => <Field key={f} label={labels[f]}><input value={r[f]} maxLength={200} onChange={e => set(i, f, e.target.value)} /></Field>)}
            </div>
            <button type="button" className="link" onClick={() => setRows(rows.filter((_, k) => k !== i))}>Zeile entfernen</button>
          </fieldset>
        ))}
        <button type="button" className="secondary" onClick={() => setRows([...rows, empty()])}>Person hinzufügen</button>
        <button disabled={busy || filled.length === 0} onClick={() => void run(() => api.post(`${base}/images/${j.id}/confirm`, { rows: filled.map(r => Object.fromEntries(Object.entries(r).filter(([, v]) => v.trim()))) }))}>
          {filled.length} {filled.length === 1 ? 'Person' : 'Personen'} bestätigen und übernehmen</button>
        <ErrorBox error={error} />
      </div>
    </div>
  )
}
