import { useRef, useState } from 'react'
import { useNavigate } from 'react-router-dom'
import { api, openFile } from '../api'
import { typePlural } from '../memberTypes'
import type { Member } from '../pages/Members'
import { Confirm } from '../privacy/shared'
import { Card, ErrorBox, Field, useAction, useLoad } from '../ui'
import PreviewCards from './PreviewCards'
import { draftOf, emptyDraft, page, size, url, type Audience, type CircularMail, type Draft, type Options, type Preview } from './model'

const audienceText: [Audience, string][] = [
  ['AllActive', 'Alle aktiven Mitglieder'], ['MemberTypes', 'Nach Mitgliedsart'], ['Course', 'Nach Kurs'], ['Functions', 'Nach Funktion'], ['SinglePersons', 'Nur einzelne Personen'],
]
const toggle = (list: string[], value: string) => (list.includes(value) ? list.filter(x => x !== value) : [...list, value])

/** Writes a draft, then shows what would be sent. Every change hides the preview, so only what was seen can be sent. */
export default function Editor({ initial, onSent }: { initial?: CircularMail; onSent?: (m: CircularMail) => void }) {
  const [stored, setStored] = useState<CircularMail | null>(initial ?? null)
  const [f, setF] = useState<Draft>(initial ? draftOf(initial) : emptyDraft)
  const [preview, setPreview] = useState<Preview | null>(null)
  const [msg, setMsg] = useState('')
  const [options, error] = useLoad(() => api.get<Options>(`${url}/options`))
  const [members, membersError] = useLoad(() => api.get<Member[]>('/api/members?status=Active'))
  const [run, actionError, busy] = useAction()
  const file = useRef<HTMLInputElement>(null)
  const nav = useNavigate()

  const set = (patch: Partial<Draft>) => { setF({ ...f, ...patch }); setPreview(null); setMsg('') }
  const save = async () => {
    const saved = stored ? await api.put<CircularMail>(`${url}/${stored.id}`, { ...f, updatedAt: stored.updatedAt }) : await api.post<CircularMail>(url, f)
    setStored(saved)
    setF(draftOf(saved))
    // The address names the draft from now on; a reload must not create a second one.
    if (!stored) history.replaceState(history.state, '', `${page}/${saved.id}`)
    return saved
  }
  const changeFiles = (change: (id: string) => Promise<CircularMail>) => run(async () => {
    setPreview(null)
    setMsg('')
    setStored(await change((await save()).id))
  })

  const total = (stored?.attachments ?? []).reduce((sum, a) => sum + a.size, 0)
  if (!options) return <ErrorBox error={error} />
  return (
    <>
      <Card title={stored ? 'Entwurf' : 'Neues Rundschreiben'}>
        <fieldset className="plain">
          <legend className="muted">Art der E-Mail</legend>
          <label className="check"><input type="radio" name="kind" checked={f.kind === 'Information'} onChange={() => set({ kind: 'Information' })} />
            <span><strong>Vereinsinformation</strong><br /><span className="muted">Treffen, Kurse, Beschlüsse und Vereinsleben. Geht an alle, die das nicht abbestellt haben.</span></span></label>
          <label className="check"><input type="radio" name="kind" checked={f.kind === 'Advertising'} onChange={() => set({ kind: 'Advertising' })} />
            <span><strong>Werbung</strong><br /><span className="muted">Auch für Sponsoren und andere. Geht nur an Mitglieder mit Einwilligung. Enthält eine Vereinsinformation auch Werbung, wähle „Werbung“.</span></span></label>
        </fieldset>
        <Field label="Betreff"><input maxLength={200} value={f.subject} onChange={e => set({ subject: e.target.value })} /></Field>
        <Field label="Text">
          <textarea rows={12} maxLength={20000} value={f.body} onChange={e => set({ body: e.target.value })} />
          <span className="muted">Platzhalter im Text: {options.bodyPlaceholders.map(p => `{${p}}`).join(', ')}; im Betreff: {options.subjectPlaceholders.map(p => `{${p}}`).join(', ')}. Internet-Adressen werden zu Links. Antwortadresse und Abmelde-Link fügt die App unten an.</span>
        </Field>
        <h3>Anhänge</h3>
        <p className="muted">PDF, JPEG oder PNG, zusammen höchstens {size(options.maxAttachmentBytes)}{total > 0 && `, bisher ${size(total)}`}.</p>
        <ul className="plain">{(stored?.attachments ?? []).map(a => <li key={a.id} className="choice">
          <div><button type="button" className="link name" onClick={() => run(() => openFile(`${url}/${stored!.id}/attachments/${a.id}`))}>{a.name}</button> <span className="muted">{size(a.size)}</span></div>
          <button type="button" className="secondary" aria-label={`${a.name} entfernen`} disabled={busy} onClick={() => changeFiles(id => api.del(`${url}/${id}/attachments/${a.id}`))}>Entfernen</button>
        </li>)}</ul>
        <Field label="Anhang hinzufügen"><input ref={file} type="file" accept="application/pdf,image/jpeg,image/png" disabled={busy} onChange={e => {
          const chosen = e.target.files?.[0]
          if (!chosen) return
          const data = new FormData()
          data.append('file', chosen)
          changeFiles(id => api.post(`${url}/${id}/attachments`, data)).finally(() => { if (file.current) file.current.value = '' })
        }} /></Field>
      </Card>

      <Card title="Empfänger">
        <Field label="Empfängergruppe"><select value={f.audience} onChange={e => set({ audience: e.target.value as Audience, removedMemberIds: [] })}>
          {audienceText.map(([key, label]) => <option key={key} value={key}>{label}</option>)}
        </select></Field>
        {f.audience === 'MemberTypes' && <div className="checks">{options.memberTypes.map(t =>
          <label key={t.type} className="check"><input type="checkbox" checked={f.memberTypes.includes(t.type)} onChange={() => set({ memberTypes: toggle(f.memberTypes, t.type) })} />{typePlural(t.type)}</label>)}</div>}
        {f.audience === 'Course' && (options.courses.length === 0 ? <p className="muted">Kein aktives Mitglied hat über den Mitgliedsantrag einen Kurs gebucht.</p>
          : <Field label="Kurs"><select value={f.courseName ?? ''} onChange={e => set({ courseName: e.target.value || null })}>
            <option value="">bitte wählen</option>{options.courses.map(c => <option key={c}>{c}</option>)}</select></Field>)}
        {f.audience === 'Functions' && (options.functions.length === 0 ? <p className="muted">Bei keinem Mitglied ist eine Funktion eingetragen.</p>
          : <div className="checks">{options.functions.map(x =>
            <label key={x} className="check"><input type="checkbox" checked={f.functions.includes(x)} onChange={() => set({ functions: toggle(f.functions, x) })} />{x}</label>)}</div>)}
        <ErrorBox error={membersError} />
        <Persons label="Zusätzlich an" members={members ?? []} chosen={f.addedMemberIds} onChange={ids => set({ addedMemberIds: ids, removedMemberIds: f.removedMemberIds.filter(x => !ids.includes(x)) })} />
        {f.audience !== 'SinglePersons' && <Persons label="Nicht an" members={members ?? []} chosen={f.removedMemberIds} onChange={ids => set({ removedMemberIds: ids, addedMemberIds: f.addedMemberIds.filter(x => !ids.includes(x)) })} />}
        <p className="muted">Wer keine eigene Adresse hat, wird über das zahlende Mitglied im Haushalt erreicht. Abbestellungen gelten auch für Personen, die du von Hand hinzufügst.</p>
      </Card>

      <Card>
        <button disabled={busy} onClick={() => run(async () => { const saved = await save(); setPreview(await api.get<Preview>(`${url}/${saved.id}/preview`)) })}>Speichern und Vorschau zeigen</button>
        <button className="secondary" disabled={busy} onClick={() => run(async () => { await save(); setMsg('Entwurf gespeichert.') })}>Nur speichern</button>
        {stored && <Confirm label="Entwurf löschen" question="Diesen Entwurf mit seinen Anhängen löschen?" yes="Ja, löschen" disabled={busy}
          onYes={() => run(async () => { await api.del(`${url}/${stored.id}`); nav(page) })} />}
        {msg && <p className="ok" role="status">{msg}</p>}
        <ErrorBox error={actionError} />
      </Card>

      {preview && stored && <PreviewCards key={preview.hash} id={stored.id} kind={f.kind} p={preview} ownAddress={options.ownAddress}
        onSent={m => { if (onSent) onSent(m); else nav(`${page}/${m.id}`, { replace: true }) }} />}
    </>
  )
}

/** Finds active members by name or number. */
function Persons({ label, members, chosen, onChange }: { label: string; members: Member[]; chosen: string[]; onChange: (ids: string[]) => void }) {
  const [search, setSearch] = useState('')
  const name = (m: Member) => `${m.firstName} ${m.lastName}`
  const words = search.toLowerCase().split(' ').filter(Boolean)
  const found = words.length === 0 ? [] : members.filter(m => !chosen.includes(m.id) && words.every(w => `${name(m)} ${m.number ?? ''} ${m.callSign ?? ''}`.toLowerCase().includes(w))).slice(0, 8)
  return (
    <>
      <Field label={label}><input type="search" placeholder="Name oder Mitgliedsnummer" autoComplete="off" value={search} onChange={e => setSearch(e.target.value)} /></Field>
      {words.length > 0 && <div className="person-results" role="group" aria-label={`${label}: Treffer`}>
        {found.length === 0 && <p className="muted">Kein aktives Mitglied gefunden.</p>}
        {found.map(m => <button key={m.id} type="button" className="link" onClick={() => { onChange([...chosen, m.id]); setSearch('') }}>{name(m)}{m.number != null && ` (${m.number})`}</button>)}
      </div>}
      {chosen.length > 0 && <div className="chips">{chosen.map(id => {
        const m = members.find(x => x.id === id)
        const text = m ? name(m) : 'nicht mehr aktiv'
        return <button key={id} type="button" className="secondary" aria-label={`${text} aus „${label}“ entfernen`} onClick={() => onChange(chosen.filter(x => x !== id))}>{text} ×</button>
      })}</div>}
    </>
  )
}
