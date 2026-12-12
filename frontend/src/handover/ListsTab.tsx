import { useState } from 'react'
import { api, date, openFile } from '../api'
import type { Member } from '../pages/Members'
import { Badge, Card, ErrorBox, Field, useAction, useLoad } from '../ui'
import { reasons, type Checklist, type Item, type Suggestion } from './model'

const stateText: Record<Item['state'], [string, 'ok' | 'warn' | 'neutral']> = { Done: ['übergeben', 'ok'], Noted: ['nicht übergeben', 'warn'], Open: ['offen', 'neutral'] }

/** Suggested and running handovers (UC-G-03). */
export default function ListsTab() {
  const [suggestions, sError, sReload] = useLoad(() => api.get<Suggestion[]>('/api/handover/suggestions'))
  const [lists, error, reload] = useLoad(() => api.get<Checklist[]>('/api/handover/checklists'))
  const [members] = useLoad(() => api.get<Member[]>('/api/members'))
  const [manual, setManual] = useState('')
  const [run, actionError, busy] = useAction(() => { sReload(); reload() })
  const start = (memberId: string, officeTermId: string | null) => run(() => api.post('/api/handover/checklists', { memberId, officeTermId }))
  const open = lists?.filter(l => l.status === 'Open') ?? []
  const closed = lists?.filter(l => l.status === 'Closed') ?? []

  return (
    <>
      <ErrorBox error={actionError ?? error ?? sError} />
      {suggestions && suggestions.length > 0 && <Card title="Vorgeschlagen">
        <p className="muted">Bei diesen Personen endet eine Funktion oder die Mitgliedschaft. Das Präsidium entscheidet, ob eine Übergabe gestartet wird.</p>
        {suggestions.map(s => <details key={s.memberId} className="entry">
          <summary><strong>{s.name}</strong> <Badge tone="warn">{reasons[s.reason] ?? s.reason}</Badge> <span className="muted">{s.items.length} Punkte</span></summary>
          {s.why.map(w => <p key={w} className="muted">{w}</p>)}
          <ul>{s.items.map(i => <li key={i.id}>{i.title}</li>)}</ul>
          <button disabled={busy} onClick={() => start(s.memberId, s.officeTermId)}>Übergabe starten</button>
        </details>)}
      </Card>}
      <Card title="Übergabe starten">
        <Field label="Person"><select value={manual} onChange={e => setManual(e.target.value)}>
          <option value="">bitte wählen</option>{(members ?? []).filter(m => m.status === 'Active' || m.status === 'Left').map(m => <option key={m.id} value={m.id}>{m.number} {m.firstName} {m.lastName}</option>)}</select></Field>
        <button disabled={busy || !manual} onClick={() => start(manual, null)}>Übergabe starten</button>
      </Card>
      {open.map(l => <ChecklistCard key={l.id} list={l} onChange={() => { reload(); sReload() }} />)}
      {lists && open.length === 0 && <Card><p className="muted">Keine offene Übergabe.</p></Card>}
      {closed.length > 0 && <details>
        <summary>Abgeschlossene Übergaben ({closed.length})</summary>
        {closed.map(l => <ChecklistCard key={l.id} list={l} onChange={reload} />)}
      </details>}
    </>
  )
}

function ChecklistCard({ list, onChange }: { list: Checklist; onChange: () => void }) {
  const [members] = useLoad(() => api.get<Member[]>('/api/members'))
  const [newItem, setNewItem] = useState('')
  const [run, error, busy] = useAction(onChange)
  const isOpen = list.status === 'Open'
  return (
    <Card title={list.name} actions={<>
      <button className="link" onClick={() => openFile(`/api/handover/checklists/${list.id}/record.pdf`)}>Protokoll (PDF)</button>
    </>}>
      <p>
        <Badge>{reasons[list.reason] ?? list.reason}{list.function ? `: ${list.function}` : ''}</Badge>{' '}
        {isOpen ? <Badge tone={list.open > 0 ? 'warn' : 'ok'}>{list.open} offen</Badge> : <Badge tone="ok">abgeschlossen am {date(list.closedOn)}{list.closedByName ? ` von ${list.closedByName}` : ''}</Badge>}
        {list.endsOn && <span className="muted"> Ende: {date(list.endsOn)}{isOpen && list.endPassed && list.open > 0 ? ' (vorbei, Erinnerung wöchentlich)' : ''}</span>}
      </p>
      <p className="muted">{list.done} übergeben, {list.noted} nicht übergeben mit Vermerk, begonnen am {date(list.startedOn)}. Die App entzieht nichts selbst: was bei der Bank, bei Anbietern und im Anmeldedienst nötig ist, steht bei den Punkten.</p>
      {list.items.map(i => <ItemRow key={i.id} list={list} item={i} members={members ?? []} editable={isOpen} onChange={onChange} />)}
      {isOpen && <>
        <div className="row"><input aria-label="Eigener Punkt" value={newItem} maxLength={200} onChange={e => setNewItem(e.target.value)} placeholder="Eigenen Punkt hinzufügen" />
          <button className="secondary" disabled={busy || !newItem.trim()} onClick={() => run(async () => { await api.post(`/api/handover/checklists/${list.id}/items`, { title: newItem }); setNewItem('') })}>Hinzufügen</button></div>
        <ErrorBox error={error} />
        <div className="row">
          <button className="secondary" disabled={busy} onClick={() => run(() => api.post(`/api/handover/checklists/${list.id}/refresh`))}>Neue Zugänge und Leihgaben übernehmen</button>
          <button disabled={busy} onClick={() => confirm('Übergabe abschließen? Danach lässt sie sich nicht mehr ändern.') && run(() => api.post(`/api/handover/checklists/${list.id}/close`))}>Abschließen</button>
        </div>
        <p className="muted">Abschließen kann ein anderes Mitglied des Präsidiums als die Person selbst. Jeder offene Punkt braucht einen Vermerk.</p>
      </>}
    </Card>
  )
}

function ItemRow({ list, item, members, editable, onChange }: { list: Checklist; item: Item; members: Member[]; editable: boolean; onChange: () => void }) {
  const [successor, setSuccessor] = useState(item.successor?.id ?? '')
  const [note, setNote] = useState(item.note ?? '')
  const [run, error, busy] = useAction(onChange)
  const [text, tone] = stateText[item.state]
  const url = `/api/handover/checklists/${list.id}/items/${item.id}`
  const changeable = editable && item.state !== 'Done'
  const dirty = (item.successor?.id ?? '') !== successor || (item.note ?? '') !== note
  return (
    <div className="entry">
      <div><strong>{item.title}</strong> <Badge tone={tone}>{text}{item.doneOn ? ` am ${date(item.doneOn)}` : ''}</Badge>{item.derived && item.state === 'Open' && <> <span className="muted">wird in der Quelle erledigt</span></>}</div>
      {item.hint && <p className="muted">{item.hint}</p>}
      {!changeable && item.successor && <p className="muted">Nachfolge: {item.successor.name}</p>}
      {!changeable && item.note && <p className="muted">Vermerk: {item.note}</p>}
      {changeable && <>
        <Field label="Nachfolge"><select value={successor} onChange={e => setSuccessor(e.target.value)}>
          <option value="">keine</option>{members.filter(m => m.status === 'Active' && m.id !== list.memberId).map(m => <option key={m.id} value={m.id}>{m.firstName} {m.lastName}</option>)}</select></Field>
        <Field label="Vermerk (wenn der Punkt nicht übergeben werden kann)"><input value={note} maxLength={1000} onChange={e => setNote(e.target.value)} /></Field>
        <div className="row">
          {item.canTick && <button disabled={busy} onClick={() => run(() => api.post(`${url}/tick`, { successorId: successor || null }))}>Übergeben und abhaken</button>}
          <button className="secondary" disabled={busy || !dirty} onClick={() => run(() => api.put(url, { successorId: successor || null, note }))}>Speichern</button>
          {item.kind === 'Manual' && <button className="link" disabled={busy} onClick={() => run(() => api.del(url))}>Entfernen</button>}
        </div>
      </>}
      <ErrorBox error={error} />
    </div>
  )
}
