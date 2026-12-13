import { useEffect, useState } from 'react'
import { api, date, today } from '../api'
import { Badge, Card, ErrorBox, Field, useAction, useLoad } from '../ui'
import { dateTime, nowLocal, riskText, type Breach, type Change, type Risk } from './model'
import { Area, Confirm, CopyText } from './shared'

const empty = {
  title: '', description: '', knownAt: '', occurredText: '', dataCategories: '', personCategories: '',
  personCount: null as number | null, recordCount: null as number | null, consequences: '', measures: '',
}
type Form = typeof empty

/** Breach register (UC-P-04). The app never reports anything itself. */
export default function BreachesTab() {
  const [list, error, reload] = useLoad(() => api.get<Breach[]>('/api/privacy/breaches'))
  const [adding, setAdding] = useState(false)
  return (
    <>
      <Card title="Vorfälle" actions={!adding && <button onClick={() => setAdding(true)}>Vorfall erfassen</button>}>
        <p>Zum Beispiel: E-Mail an die falsche Person, verlorenes Notebook, fremder Zugriff. Erfasse jeden Vorfall, auch wenn er nicht gemeldet wird. Besteht ein Risiko für die betroffenen Personen, musst du ihn der Österreichischen Datenschutzbehörde melden, und zwar innerhalb von 72 Stunden ab dem Bekanntwerden.</p>
        {adding && <BreachForm initial={{ ...empty, knownAt: nowLocal() }} onCancel={() => setAdding(false)} onSave={async f => { await api.post('/api/privacy/breaches', f); setAdding(false); reload() }} />}
        <ErrorBox error={error} />
        {list?.length === 0 && <p className="muted">Keine Vorfälle erfasst.</p>}
      </Card>
      {list?.map(b => <Entry key={b.id} b={b} onSaved={reload} />)}
    </>
  )
}

function Countdown({ b }: { b: Breach }) {
  const [now, setNow] = useState(() => Date.now())
  useEffect(() => {
    const timer = setInterval(() => setNow(Date.now()), 30_000)
    return () => clearInterval(timer)
  }, [])
  if (!b.countdownRunning) return null
  const minutes = Math.floor((new Date(b.dueAt).getTime() - now) / 60_000)
  if (minutes < 0) return <p className="error">Die 72 Stunden sind am {b.dueAtText} abgelaufen. Melde trotzdem, wenn eine Meldung nötig ist, und begründe die Verspätung.</p>
  return <div className="notice"><p><strong>Noch {Math.floor(minutes / 60)} Stunden {minutes % 60} Minuten</strong> für die Meldung, bis {b.dueAtText}.</p></div>
}

function Entry({ b, onSaved }: { b: Breach; onSaved: () => void }) {
  const [editing, setEditing] = useState(false)
  const [text, setText] = useState<string | null>(null)
  const [history, setHistory] = useState<Change[] | null>(null)
  const done = () => { setText(null); setHistory(null); onSaved() }
  const [run, error, busy] = useAction()
  const url = `/api/privacy/breaches/${b.id}`
  return (
    <Card title={`Vorfall ${b.number}: ${b.title}`} actions={b.closedAt ? <Badge tone="ok">abgeschlossen</Badge> : <Badge tone="warn">offen</Badge>}>
      <Countdown b={b} />
      {editing ? <BreachForm initial={{ ...b, knownAt: b.knownAtLocal }} onCancel={() => setEditing(false)} onSave={async f => { await api.put(url, f); setEditing(false); done() }} /> : <>
        <dl className="facts">
          <dt>Bekannt seit</dt><dd>{dateTime(b.knownAt)}</dd>
          <dt>Was ist passiert</dt><dd>{b.description}</dd>
          <dt>Zeitpunkt des Vorfalls</dt><dd>{b.occurredText || '–'}</dd>
          <dt>Betroffene Daten</dt><dd>{b.dataCategories || '–'}{b.recordCount != null && ` (etwa ${b.recordCount} Datensätze)`}</dd>
          <dt>Betroffene Personen</dt><dd>{b.personCategories || '–'}{b.personCount != null && ` (etwa ${b.personCount})`}</dd>
          <dt>Folgen</dt><dd>{b.consequences || '–'}</dd>
          <dt>Maßnahmen</dt><dd>{b.measures || '–'}</dd>
          <dt>Risiko</dt><dd><Badge tone={riskText[b.risk][1]}>{riskText[b.risk][0]}</Badge>{b.riskReason && ` ${b.riskReason}`}{b.assessedBy && <span className="muted"> ({b.assessedBy}, {dateTime(b.assessedAt)})</span>}</dd>
          <dt>Meldung</dt><dd>{b.reportedAt ? `gemeldet am ${dateTime(b.reportedAt)}${b.reportReference ? `, Geschäftszahl ${b.reportReference}` : ''}${b.lateReason ? `. Verspätet: ${b.lateReason}` : ''}`
            : b.noReportReason ? `keine Meldung: ${b.noReportReason}` : 'noch nicht entschieden'}</dd>
          {(b.risk === 'High' || b.personsInformedOn || b.personsNotInformedReason) && <><dt>Information der Personen</dt>
            <dd>{b.personsInformedOn ? `am ${date(b.personsInformedOn)}` : b.personsNotInformedReason ? `nicht informiert: ${b.personsNotInformedReason}` : 'noch offen'}</dd></>}
        </dl>
        {b.open.length > 0 && <><h3>Nächste Schritte</h3><ul>{b.open.map(o => <li key={o}>{o}</li>)}</ul></>}
        <button className="secondary" onClick={() => setEditing(true)}>Angaben bearbeiten</button>
        <button className="secondary" disabled={busy} onClick={() => run(async () => setText((await api.get<{ text: string }>(`${url}/notification-text`)).text))}>Text für die Meldung</button>
        <button className="secondary" disabled={busy} onClick={() => run(async () => setHistory(await api.get<Change[]>(`${url}/history`)))}>Verlauf</button>
        {b.open.length === 0 && !b.closedAt && <Confirm label="Abschließen" yes="Ja, abschließen" question="Sind alle Angaben vollständig?" disabled={busy}
          onYes={() => run(async () => { await api.post(`${url}/close`); done() })} />}
        {text != null && <div className="panel"><p>Kopier den Text in das Formular der Datenschutzbehörde (dsb.gv.at). Die App meldet nichts selbst. Trag die Meldung danach hier ein.</p>
          <CopyText label="Text" text={text} /></div>}
        {history && <History items={history} />}
        <RiskForm key={`r${b.risk}`} b={b} url={url} onDone={done} />
        <ReportForm key={`m${b.risk}${b.reportedAt}${b.noReportReason}`} b={b} url={url} onDone={done} />
        {(b.risk === 'High' || b.personsInformedOn != null) && <PersonsForm b={b} url={url} onDone={done} />}
      </>}
      <ErrorBox error={error} />
    </Card>
  )
}

const fieldLabels: Record<string, string> = {
  title: 'Bezeichnung', description: 'Was ist passiert', knownat: 'Bekannt seit', occurredtext: 'Zeitpunkt des Vorfalls',
  datacategories: 'Betroffene Daten', personcategories: 'Betroffene Personen', personcount: 'Zahl der Personen', recordcount: 'Zahl der Datensätze',
  consequences: 'Folgen', measures: 'Maßnahmen', risk: 'Risiko', riskreason: 'Begründung des Risikos', assessedby: 'Bewertet von', assessedat: 'Bewertet am',
  reportedat: 'Gemeldet am', reportreference: 'Geschäftszahl', latereason: 'Grund der Verspätung', noreportreason: 'Grund für keine Meldung',
  personsinformedon: 'Personen informiert am', personsnotinformedreason: 'Grund, warum Personen nicht informiert wurden', closedat: 'Abgeschlossen am', closedby: 'Abgeschlossen von',
}

function History({ items }: { items: Change[] }) {
  const one = (v: unknown) => v == null || v === '' ? 'leer' : typeof v === 'string' && v in riskText ? riskText[v as Risk][0] : String(v)
  const show = (v: unknown) => Array.isArray(v) ? `${one(v[0])} → ${one(v[1])}` : one(v)
  const label = (k: string) => fieldLabels[k.toLowerCase()] ?? k
  return <div className="panel"><h3>Verlauf</h3>{items.map((c, i) => <details key={i} className="entry">
    <summary>{dateTime(c.at)}, {c.actor}: {c.action === 'Added' ? 'angelegt' : 'geändert'}</summary>
    <ul>{Object.entries(c.changes).map(([k, v]) => <li key={k}>{label(k)}: {show(v)}</li>)}</ul></details>)}</div>
}

function RiskForm({ b, url, onDone }: { b: Breach; url: string; onDone: () => void }) {
  const [risk, setRisk] = useState<Risk | ''>(b.risk === 'NotAssessed' ? '' : b.risk)
  const [reason, setReason] = useState(b.riskReason)
  const [run, error, busy] = useAction(onDone)
  return (
    <details className="entry" open={b.risk === 'NotAssessed'}>
      <summary>Risiko bewerten</summary>
      <form onSubmit={e => { e.preventDefault(); run(() => api.post(`${url}/risk`, { risk, reason })) }}>
        <Field label="Risiko für die betroffenen Personen"><select required value={risk} onChange={e => setRisk(e.target.value as Risk)}>
          <option value="">bitte wählen</option><option value="Unlikely">voraussichtlich kein Risiko</option><option value="Likely">Risiko</option><option value="High">hohes Risiko</option></select></Field>
        <p className="muted">Bei einem Risiko ist eine Meldung nötig. Bei hohem Risiko müssen auch die betroffenen Personen informiert werden.</p>
        <Area label="Begründung" value={reason} onChange={setReason} />
        <ErrorBox error={error} /><button disabled={busy}>Bewertung speichern</button>
      </form>
    </details>
  )
}

function ReportForm({ b, url, onDone }: { b: Breach; url: string; onDone: () => void }) {
  const [reported, setReported] = useState(b.noReportReason ? 'no' : 'yes')
  const [f, setF] = useState({ reportedAt: nowLocal(), reference: b.reportReference ?? '', lateReason: b.lateReason ?? '', noReportReason: b.noReportReason ?? '' })
  const [run, error, busy] = useAction(onDone)
  return (
    <details className="entry">
      <summary>Meldung eintragen</summary>
      <form onSubmit={e => { e.preventDefault(); run(() => api.post(`${url}/report`, reported === 'yes' ? { ...f, noReportReason: null } : { reportedAt: null, noReportReason: f.noReportReason })) }}>
        <Field label="Entscheidung"><select value={reported} onChange={e => setReported(e.target.value)}><option value="yes">Ich habe den Vorfall gemeldet</option><option value="no" disabled={b.risk === 'High'}>Keine Meldung{b.risk === 'High' && ' (bei hohem Risiko nicht möglich)'}</option></select></Field>
        {reported === 'yes' ? <>
          <div className="grid2">
            <Field label="Gemeldet am"><input type="datetime-local" required value={f.reportedAt} onChange={e => setF({ ...f, reportedAt: e.target.value })} /></Field>
            <Field label="Geschäftszahl (falls bekannt)"><input value={f.reference} onChange={e => setF({ ...f, reference: e.target.value })} /></Field>
          </div>
          <Area label={`Grund der Verspätung (nur bei Meldung nach ${b.dueAtText})`} value={f.lateReason} onChange={lateReason => setF({ ...f, lateReason })} />
        </> : <Area label="Begründung, warum nicht gemeldet wird (Pflicht)" value={f.noReportReason} onChange={noReportReason => setF({ ...f, noReportReason })} />}
        <ErrorBox error={error} /><button disabled={busy}>Speichern</button>
      </form>
    </details>
  )
}

function PersonsForm({ b, url, onDone }: { b: Breach; url: string; onDone: () => void }) {
  const [f, setF] = useState({ informedOn: b.personsInformedOn ?? '', notInformedReason: b.personsNotInformedReason ?? '' })
  const [run, error, busy] = useAction(onDone)
  return (
    <details className="entry">
      <summary>Information der betroffenen Personen</summary>
      <form onSubmit={e => { e.preventDefault(); run(() => api.post(`${url}/persons`, { informedOn: f.informedOn || null, notInformedReason: f.notInformedReason })) }}>
        <p>Sag den Personen in einfachen Worten, was passiert ist, welche Folgen möglich sind, was der Verein tut und an wen sie sich wenden können.</p>
        <Field label="Informiert am"><input type="date" max={today()} value={f.informedOn} onChange={e => setF({ ...f, informedOn: e.target.value })} /></Field>
        {!f.informedOn && <Area label="Oder Begründung, warum nicht" value={f.notInformedReason} onChange={notInformedReason => setF({ ...f, notInformedReason })} />}
        <ErrorBox error={error} /><button disabled={busy}>Speichern</button>
      </form>
    </details>
  )
}

function BreachForm({ initial, onSave, onCancel }: { initial: Form; onSave: (f: Form) => Promise<void>; onCancel: () => void }) {
  const [f, setF] = useState<Form>(() => Object.fromEntries(Object.keys(empty).map(k => [k, initial[k as keyof Form]])) as Form)
  const [run, error, busy] = useAction()
  const set = (patch: Partial<Form>) => setF({ ...f, ...patch })
  const count = (v: string) => v === '' ? null : Number(v)
  return (
    <form className="panel" onSubmit={e => { e.preventDefault(); run(() => onSave(f)) }}>
      <p className="notice">Schreib keine Namen hinein: Das Register bleibt dauerhaft gespeichert. Fehlende Angaben kannst du später ergänzen.</p>
      <div className="grid2">
        <Field label="Bezeichnung"><input required value={f.title} onChange={e => set({ title: e.target.value })} /></Field>
        <Field label="Dem Verein bekannt seit"><input type="datetime-local" required value={f.knownAt} onChange={e => set({ knownAt: e.target.value })} /></Field>
      </div>
      <Area label="Was ist passiert?" value={f.description} onChange={description => set({ description })} />
      <Field label="Wann ist es passiert?"><input value={f.occurredText} onChange={e => set({ occurredText: e.target.value })} /></Field>
      <Area label="Welche Daten sind betroffen?" value={f.dataCategories} onChange={dataCategories => set({ dataCategories })} />
      <Area label="Welche Personen sind betroffen? (Gruppen, keine Namen)" value={f.personCategories} onChange={personCategories => set({ personCategories })} />
      <div className="grid2">
        <Field label="Ungefähre Zahl der Personen"><input type="number" min={0} value={f.personCount ?? ''} onChange={e => set({ personCount: count(e.target.value) })} /></Field>
        <Field label="Ungefähre Zahl der Datensätze"><input type="number" min={0} value={f.recordCount ?? ''} onChange={e => set({ recordCount: count(e.target.value) })} /></Field>
      </div>
      <Area label="Wahrscheinliche Folgen" value={f.consequences} onChange={consequences => set({ consequences })} />
      <Area label="Was wurde getan, was ist geplant?" value={f.measures} onChange={measures => set({ measures })} />
      <ErrorBox error={error} />
      <button disabled={busy}>Speichern</button>
      <button type="button" className="secondary" onClick={onCancel}>Abbrechen</button>
    </form>
  )
}
