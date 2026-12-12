import { useEffect, useRef, useState } from 'react'
import { api, date } from '../api'
import { decidedByText } from '../memberTypes'
import { Badge, Card, ErrorBox, Field, useAction, useLoad } from '../ui'
import { base, dateTime, linkText, statusText, type FieldState, type Overview, type Person, type PersonDetail, type Status } from './model'

type ActiveMember = { id: string; number: number | null; firstName: string; lastName: string }

/** UC-T-03: the list of staged persons and what is known about each. */
export default function Persons({ overview, onChange }: { overview: Overview; onChange: () => void }) {
  const [persons, error, reload] = useLoad(() => api.get<Person[]>(`${base}/persons`))
  const [filter, setFilter] = useState<Status | 'Todo' | ''>('Todo')
  const [q, setQ] = useState('')
  const [selected, setSelected] = useState<string | null>(null)
  const needsWork = (p: Person) => p.status === 'Open' || (p.status === 'Member' && (p.contradictions > 0 || p.hasDuplicates || p.link === 'ToReview'))
  const shown = (persons ?? []).filter(p => (filter === '' || (filter === 'Todo' ? needsWork(p) : p.status === filter))
    && `${p.name} ${p.callSign ?? ''}`.toLowerCase().includes(q.toLowerCase()))
  const changed = () => { reload(); onChange() }

  if (selected) return <PersonView id={selected} overview={overview} persons={persons ?? []} onChange={changed} onBack={() => { setSelected(null); window.scrollTo(0, 0) }} />
  return (
    <Card title="Personen klären" actions={
      <select aria-label="Auswahl" value={filter} onChange={e => setFilter(e.target.value as Status)}>
        <option value="Todo">noch zu klären</option><option value="Member">Mitglied</option><option value="NotMember">kein Mitglied</option><option value="">alle</option>
      </select>}>
      <input type="search" aria-label="Personen suchen" placeholder="Suchen …" value={q} onChange={e => setQ(e.target.value)} />
      <ErrorBox error={error} />
      {persons && <p className="muted">{shown.length} von {persons.length} Personen</p>}
      {shown.map(p => (
        <div key={p.id} className="choice">
          <div>
            <button className="link name" onClick={() => setSelected(p.id)}>{p.name}</button>{p.callSign && <span className="muted"> {p.callSign}</span>}
            <div className="muted">{p.sources.join(', ')}{p.lastPayment && `; letzte Zahlung ${p.lastPayment}`}</div>
            {p.missing.length > 0 && <div className="muted">Fehlt: {p.missing.join(', ')}</div>}
          </div>
          <span className="badges">
            {p.contradictions > 0 && <Badge tone="warn">{p.contradictions} {p.contradictions === 1 ? 'Widerspruch' : 'Widersprüche'}</Badge>}
            {p.hasDuplicates && <Badge tone="warn">mögliche Dublette</Badge>}
            {p.memberNumber !== null && <Badge>Mitglied Nr. {p.memberNumber}</Badge>}
            {p.hasApplication && <Badge tone="warn">offener Antrag</Badge>}
            {p.goneFromSource && <Badge>fehlt in letzter Datei</Badge>}
            {p.link && <Badge tone={linkText[p.link][1]}>{linkText[p.link][0]}</Badge>}
            {p.hasNote && <Badge>Notiz</Badge>}
            <Badge tone={statusText[p.status][1]}>{statusText[p.status][0]}</Badge>
          </span>
        </div>
      ))}
    </Card>
  )
}

function PersonView({ id, overview, persons, onChange, onBack }: { id: string; overview: Overview; persons: Person[]; onChange: () => void; onBack: () => void }) {
  const [p, error, reload] = useLoad(() => api.get<PersonDetail>(`${base}/persons/${id}`), [id])
  const changed = () => { reload(); onChange() }
  const [run, actionError, busy] = useAction(changed)
  const heading = useRef<HTMLHeadingElement>(null)
  useEffect(() => { window.scrollTo(0, 0); heading.current?.focus() }, [id])
  const url = `${base}/persons/${id}`

  return (
    <>
      <p><button className="link" onClick={onBack}>Zurück zur Liste</button></p>
      <ErrorBox error={error} />
      {p && <>
        <h1 ref={heading} tabIndex={-1}>{p.name} <Badge tone={statusText[p.status][1]}>{statusText[p.status][0]}</Badge></h1>
        <ErrorBox error={actionError} />
        {p.member && <p className="notice-line">Verknüpft mit {p.member.name} ({p.member.detail}). Die Übernahme ergänzt dieses Mitglied, statt ein neues anzulegen. <button className="link" disabled={busy} onClick={() => run(() => api.post(`${url}/unlink`))}>Verknüpfung lösen</button></p>}
        {p.application && <p className="notice-line">Verknüpft mit dem Antrag von {p.application.name} ({p.application.detail}). <button className="link" disabled={busy} onClick={() => run(() => api.post(`${url}/unlink`))}>Verknüpfung lösen</button></p>}
        <Decision key={`${p.status}|${p.note}`} p={p} onDone={changed} />
        <Card title="Daten">
          {p.fields.map(f => <FieldRow key={f.field} f={f} url={url} overview={overview} onDone={changed} />)}
        </Card>
        {p.evidence.length > 0 && <Card title="Weitere Hinweise aus den Quellen">
          <p className="muted">Nur als Hilfe für die Entscheidung; wird nicht übernommen.</p>
          <dl className="facts">{p.evidence.map((e, i) => <div key={i} className="pair"><dt>{e.label}</dt><dd>{e.display} <span className="muted">({e.source})</span></dd></div>)}</dl>
        </Card>}
        {!p.member && <Membership key={`${p.memberType}|${p.householdPersonId}|${p.householdMemberId}|${p.exemptionProofUntil}`} p={p} persons={persons} overview={overview} onDone={changed} />}
        <PersonalLink p={p} onDone={changed} />
        {p.merged.length > 0 && <Card title="Zusammengeführt mit">
          {p.merged.map(m => (
            <div key={m.id} className="choice">
              <div>{m.name} <span className="muted">({m.sources.join(', ')}, am {date(m.mergedAt)})</span>{m.note && <div className="muted">Notiz: {m.note}</div>}</div>
              <button className="link" disabled={busy} onClick={() => run(() => api.post(`${url}/split`, { personId: m.id }))}>Wieder trennen</button>
            </div>
          ))}
        </Card>}
      </>}
    </>
  )
}

function Decision({ p, onDone }: { p: PersonDetail; onDone: () => void }) {
  const [note, setNote] = useState(p.note ?? '')
  const [run, error, busy] = useAction(onDone)
  const decide = (status: Status) => run(() => api.put(`${base}/persons/${p.id}/decision`, { status, note }))
  return (
    <Card title="Entscheidung">
      {p.decidedBy && p.decidedAt && <p className="muted">Entschieden von {p.decidedBy} am {date(p.decidedAt)}.</p>}
      <Field label="Notiz (nur für das Präsidium, wird nicht übernommen)"><textarea value={note} maxLength={2000} onChange={e => setNote(e.target.value)} /></Field>
      <div className="row">
        <button className={p.status === 'Member' ? '' : 'secondary'} aria-pressed={p.status === 'Member'} disabled={busy} onClick={() => decide('Member')}>Mitglied</button>
        <button className={p.status === 'NotMember' ? '' : 'secondary'} aria-pressed={p.status === 'NotMember'} disabled={busy} onClick={() => decide('NotMember')}>Kein Mitglied</button>
        <button className={p.status === 'Open' ? '' : 'secondary'} aria-pressed={p.status === 'Open'} disabled={busy} onClick={() => decide('Open')}>Noch offen</button>
        {note !== (p.note ?? '') && <button className="link" disabled={busy} onClick={() => decide(p.status)}>Nur Notiz speichern</button>}
      </div>
      {p.status === 'NotMember' && <p className="muted">Die Daten dieser Person werden mit der nächsten Übernahme gelöscht.</p>}
      <ErrorBox error={error} />
    </Card>
  )
}

const inputType: Record<string, string> = { Email: 'email', Phone: 'tel', BirthDate: 'date', EntryDate: 'date' }

function FieldRow({ f, url, overview, onDone }: { f: FieldState; url: string; overview: Overview; onDone: () => void }) {
  const [edit, setEdit] = useState(false)
  const [run, error, busy] = useAction(() => { setEdit(false); onDone() })
  const choose = (value: string | null) => run(() => api.put(`${url}/choices/${f.field}`, { value }))
  const unknown = f.field === 'EntryDate' ? 'unbekannt' : 'fehlt'
  const several = f.status === 'Contradiction' || f.values.length > 1
  return (
    <div className="field-state">
      <div className="choice plain">
        <div>
          <span className="muted">{f.label}</span>
          <div>{f.display ?? <span className="muted">{f.status === 'Contradiction' ? 'noch zu wählen' : f.leftEmpty ? 'bewusst leer' : unknown}</span>}
            {f.status === 'Contradiction' && <> <Badge tone="warn">{f.chosenBy ? 'neuer Wert' : 'Widerspruch'}</Badge></>}</div>
          {f.chosenBy && f.chosenAt && <div className="muted">gewählt von {f.chosenBy} am {date(f.chosenAt)}</div>}
          {!several && f.values[0] && <div className="muted">{f.values[0].sources.join(', ')}{f.values[0].gone && ' (fehlt in der letzten Datei)'}</div>}
          {f.locked && <div className="muted">Bleibt, wie es beim Mitglied eingetragen ist.</div>}
        </div>
        {!f.locked && !edit && <span>
          <button className="link" disabled={busy} aria-label={`${f.label} ändern`} onClick={() => setEdit(true)}>{f.display ? 'Ändern' : 'Eintragen'}</button>
          {f.chosenBy && <button className="link" disabled={busy} aria-label={`Auswahl bei ${f.label} zurücknehmen`} onClick={() => run(() => api.del(`${url}/choices/${f.field}`))}>Zurücknehmen</button>}
        </span>}
      </div>
      {several && <ul className="values">{f.values.map(v => (
        <li key={v.value}>
          <span>{v.display} <span className="muted">({v.sources.join(', ')}{v.gone && '; fehlt in der letzten Datei'})</span>{v.isNew && <> <Badge tone="warn">neu</Badge></>}</span>
          {!f.locked && (v.chosen && f.status !== 'Contradiction' ? <Badge tone="ok">gewählt</Badge>
            : <button className="secondary" disabled={busy} onClick={() => choose(v.value)}>{v.chosen ? 'Dabei bleiben' : 'Wählen'}</button>)}
        </li>))}
        {f.status === 'Contradiction' && f.chosenBy && !f.values.some(v => v.chosen) && <li><span>{f.display ?? 'leer'} <span className="muted">(bisherige Auswahl)</span></span>
          <button className="secondary" disabled={busy} onClick={() => choose(f.value)}>Dabei bleiben</button></li>}
      </ul>}
      {edit && <Editor f={f} overview={overview} busy={busy} onSave={choose} onCancel={() => setEdit(false)} />}
      <ErrorBox error={error} />
    </div>
  )
}

function Editor({ f, overview, busy, onSave, onCancel }: { f: FieldState; overview: Overview; busy: boolean; onSave: (v: string | null) => void; onCancel: () => void }) {
  const [value, setValue] = useState(f.value ?? '')
  const [street = '', postalCode = '', city = ''] = value.split('\n')
  const part = (s: string, p: string, c: string) => setValue([s, p, c].join('\n'))
  return (
    <form onSubmit={e => { e.preventDefault(); onSave(value.trim() ? value : null) }}>
      {f.field === 'Address' ? <div className="grid3">
        <Field label="Straße"><input autoFocus value={street} maxLength={200} onChange={e => part(e.target.value, postalCode, city)} /></Field>
        <Field label="PLZ"><input value={postalCode} maxLength={10} onChange={e => part(street, e.target.value, city)} /></Field>
        <Field label="Ort"><input value={city} maxLength={100} onChange={e => part(street, postalCode, e.target.value)} /></Field>
      </div> : <Field label={f.label}>
        {f.field === 'FeeCategory' ? <select autoFocus value={value} onChange={e => setValue(e.target.value)}><option value="">Standard</option>{overview.feeCategories.map(c => <option key={c.key} value={c.key}>{c.label}</option>)}</select>
          : <input autoFocus type={inputType[f.field] ?? 'text'} value={value} onChange={e => setValue(e.target.value)} />}
      </Field>}
      {f.field === 'EntryDate' && <p className="muted">Nur das echte Datum eintragen. Ist es nicht bekannt, bleibt es „unbekannt“.</p>}
      <div className="row">
        <button disabled={busy}>Speichern</button>
        {f.values.length > 0 && <button type="button" className="secondary" disabled={busy} onClick={() => onSave(null)}>Feld leer lassen</button>}
        <button type="button" className="link" onClick={onCancel}>Abbrechen</button>
      </div>
    </form>
  )
}

function Membership({ p, persons, overview, onDone }: { p: PersonDetail; persons: Person[]; overview: Overview; onDone: () => void }) {
  const [members] = useLoad(() => api.get<ActiveMember[]>('/api/members?status=Active'))
  const [type, setType] = useState(p.memberType)
  const [proof, setProof] = useState(p.exemptionProofUntil ?? '')
  const [head, setHead] = useState(p.householdPersonId ? `p:${p.householdPersonId}` : p.householdMemberId ? `m:${p.householdMemberId}` : '')
  const [run, error, busy] = useAction(onDone)
  const info = overview.memberTypes.find(t => t.type === type)
  const dirty = type !== p.memberType || proof !== (p.exemptionProofUntil ?? '') || head !== (p.householdPersonId ? `p:${p.householdPersonId}` : p.householdMemberId ? `m:${p.householdMemberId}` : '')
  return (
    <Card title="Mitgliedschaft">
      <div className="grid2">
        <Field label="Art"><select value={type} onChange={e => setType(e.target.value)}>{overview.memberTypes.map(t => <option key={t.type} value={t.type}>{t.label}</option>)}</select></Field>
        <Field label="Nachweis für Befreiung gültig bis"><input type="date" value={proof} onChange={e => setProof(e.target.value)} /></Field>
      </div>
      {info && type !== 'Supporting' && <p className="muted">{info.pluralLabel} brauchen bei der Übernahme einen {decidedByText(info.decidedBy)}{!info.paysFee && ' und zahlen keinen Beitrag'}.</p>}
      {p.isHouseholdHead ? <p className="muted">Andere Personen im Haushalt zahlen über diese Person.</p>
        : <Field label="Gehört zum Haushalt von (zahlt den gemeinsamen Beitrag)"><select value={head} onChange={e => setHead(e.target.value)}>
          <option value="">niemandem, zahlt selbst</option>
          <optgroup label="In dieser Übernahme">{persons.filter(x => x.id !== p.id && x.status !== 'NotMember').map(x => <option key={x.id} value={`p:${x.id}`}>{x.name}</option>)}</optgroup>
          <optgroup label="Mitglieder in der App">{(members ?? []).map(m => <option key={m.id} value={`m:${m.id}`}>{m.firstName} {m.lastName} (Nr. {m.number})</option>)}</optgroup>
        </select></Field>}
      <button disabled={busy || !dirty} onClick={() => run(() => api.put(`${base}/persons/${p.id}/membership`, {
        memberType: type, exemptionProofUntil: proof || null, householdPersonId: head.startsWith('p:') ? head.slice(2) : null, householdMemberId: head.startsWith('m:') ? head.slice(2) : null,
      }))}>Speichern</button>
      <ErrorBox error={error} />
    </Card>
  )
}

function PersonalLink({ p, onDone }: { p: PersonDetail; onDone: () => void }) {
  const [preview, setPreview] = useState<{ to: string; subject: string; body: string; warnings: string[] } | null>(null)
  const [run, error, busy] = useAction()
  const url = `${base}/persons/${p.id}`
  const act = (fn: () => Promise<unknown>) => run(async () => { await fn(); setPreview(null); onDone() })
  const l = p.link
  const pending = l?.state === 'Sent' || l?.state === 'Guardian'
  return (
    <Card title="Person selbst ergänzen lassen">
      <p className="muted">Die Person bekommt per E-Mail einen persönlichen Link und sieht dort nur die eigenen Daten, keine Quellen und keine Notizen. Was sie einträgt, prüfst du hier.</p>
      {l && <>
        <p><Badge tone={linkText[l.state][1]}>{linkText[l.state][0]}</Badge></p>
        <p className="muted">Verschickt am {dateTime(l.sentAt)} von {l.sentBy} an {l.email}. {l.completedAt ? `Ausgefüllt am ${dateTime(l.completedAt)}${l.guardianName ? `, bestätigt von ${l.guardianName}` : ''}.` : `Gültig bis ${dateTime(l.expiresAt)}.`}</p>
        {l.declarations.length > 0 && <><p className="muted">Abgegebene Erklärungen:</p><ul>{l.declarations.map(d => <li key={d}>{d}</li>)}</ul></>}
      </>}
      {l?.state === 'ToReview' && <>
        <p>Die Angaben stehen oben bei den Daten als Quelle „Angaben der Person“.</p>
        <div className="row">
          <button disabled={busy} onClick={() => act(() => api.post(`${url}/review`, { accept: true }))}>Alle Angaben übernehmen</button>
          <button className="secondary" disabled={busy} onClick={() => act(() => api.post(`${url}/review`, { accept: false }))}>Geprüft, ich wähle einzeln</button>
        </div>
      </>}
      {pending && <button className="link" disabled={busy} onClick={() => act(() => api.del(`${url}/link`))}>Link ungültig machen</button>}
      {!preview && <button className="secondary" disabled={busy} onClick={() => run(async () => setPreview(await api.get(`${url}/link-preview`)))}>{l ? 'Neuen Link vorbereiten' : 'Link vorbereiten'}</button>}
      {preview && <>
        {preview.warnings.map(w => <p key={w} className="notice-line">{w}</p>)}
        <p>An: <strong>{preview.to}</strong><br />Betreff: {preview.subject}</p>
        <pre className="preview">{preview.body}</pre>
        <div className="row">
          <button disabled={busy} onClick={() => act(() => api.post(`${url}/link`))}>Jetzt senden</button>
          <button className="link" onClick={() => setPreview(null)}>Abbrechen</button>
        </div>
      </>}
      <ErrorBox error={error} />
    </Card>
  )
}
