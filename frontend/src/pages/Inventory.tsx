import { useState } from 'react'
import { useNavigate, useParams } from 'react-router-dom'
import { api, date, eur, openFile, today } from '../api'
import type { Member } from './Members'
import { Badge, Card, ErrorBox, Field, useAction, useLoad } from '../ui'
import { deletePhoto, uploadPhoto, useProtectedImage } from '../photos'

type Item = { id: string; number: number; name: string; category: string | null; serialNumber: string | null; location: string | null; value: number | null; condition: string; nextCheckDue: string | null; photoKey: string | null; photoContentType: string | null; thumbnailKey: string | null; photoUpdatedAt: string | null }
type Loan = { id: string; memberId: string; lentOn: string; dueOn: string; returnedOn: string | null }
type Maintenance = { id: string; date: string; text: string; by: string }

const cond: Record<string, [string, 'ok' | 'warn' | 'bad' | 'neutral']> = { Good: ['gut', 'ok'], Worn: ['abgenutzt', 'warn'], Defective: ['defekt', 'bad'], Retired: ['ausgemustert', 'neutral'] }
const label = (n: number) => `INV-${String(n).padStart(4, '0')}`
const photoUrl = (i: Item, thumbnail = false) => `/api/inventory/${i.id}/photo?${thumbnail ? 'thumbnail=true&' : ''}v=${encodeURIComponent(i.photoUpdatedAt ?? '')}`

/** List thumbnail; a camera icon for photos without preview (HEIC), nothing without photo. */
function Thumb({ item }: { item: Item }) {
  const src = useProtectedImage(item.thumbnailKey ? photoUrl(item, true) : null)
  if (src) return <img className="thumb" src={src} alt="" loading="lazy" />
  return <span className="thumb muted">{item.photoKey ? 'Foto' : ''}</span>
}

export default function Inventory() {
  const { id } = useParams()
  const nav = useNavigate()
  const [items, error, reload] = useLoad(() => api.get<Item[]>('/api/inventory'))
  const [f, setF] = useState({ name: '', category: '', serialNumber: '', location: '', value: '' })
  const [q, setQ] = useState('')
  const [run, actionError, busy] = useAction(reload)

  if (id) return <ItemDetail id={id} onBack={() => { nav('/inventar'); reload() }} />
  return (
    <>
      <Card title="Inventar">
        <input placeholder="Suchen …" value={q} onChange={e => setQ(e.target.value)} />
        <ErrorBox error={error} />
        <table><tbody>{(items ?? []).filter(i => `${i.name} ${i.category} ${i.location} ${label(i.number)}`.toLowerCase().includes(q.toLowerCase())).map(i => (
          <tr key={i.id} className="clickable" onClick={() => nav(`/inventar/${i.id}`)}>
            <td className="thumb-cell"><Thumb item={i} /></td><td>{label(i.number)}</td><td>{i.name}<br /><span className="muted">{i.location}</span></td>
            <td><Badge tone={cond[i.condition]?.[1]}>{cond[i.condition]?.[0]}</Badge></td></tr>))}</tbody></table>
      </Card>
      <Card title="Gegenstand anlegen">
        <div className="grid2">
          <Field label="Bezeichnung"><input value={f.name} onChange={e => setF({ ...f, name: e.target.value })} /></Field>
          <Field label="Kategorie"><input value={f.category} onChange={e => setF({ ...f, category: e.target.value })} /></Field>
          <Field label="Seriennummer"><input value={f.serialNumber} onChange={e => setF({ ...f, serialNumber: e.target.value })} /></Field>
          <Field label="Standort"><input value={f.location} onChange={e => setF({ ...f, location: e.target.value })} /></Field>
          <Field label="Wert"><input type="number" step="0.01" value={f.value} onChange={e => setF({ ...f, value: e.target.value })} /></Field>
        </div>
        <ErrorBox error={actionError} />
        <button disabled={busy || !f.name} onClick={() => run(async () => {
          await api.post('/api/inventory', { ...f, value: f.value ? +f.value : null, purchaseDate: null, responsibleMemberId: null, notes: null, nextCheckDue: null })
          setF({ name: '', category: '', serialNumber: '', location: '', value: '' })
        })}>Anlegen</button>
      </Card>
    </>
  )
}

function ItemDetail({ id, onBack }: { id: string; onBack: () => void }) {
  const [data, error, reload] = useLoad(() => api.get<{ item: Item; loans: Loan[]; maintenance: Maintenance[] }>(`/api/inventory/${id}`), [id])
  const [members] = useLoad(() => api.get<Member[]>('/api/members?status=Active'))
  const [memberId, setMemberId] = useState('')
  const [dueOn, setDueOn] = useState('')
  const [ret, setRet] = useState('Good')
  const [m, setM] = useState({ text: '', next: '' })
  const [run, actionError, busy] = useAction(reload)
  const it = data?.item
  // Browsers other than Safari cannot show HEIC; then the preview (if any) is shown.
  const showable = it?.photoKey && !it.photoContentType?.includes('heic')
  const photo = useProtectedImage(it?.photoKey ? photoUrl(it, !showable && !!it.thumbnailKey) : null)
  if (!data) return <ErrorBox error={error} />
  const { item, loans, maintenance } = data
  const openLoan = loans.find(l => !l.returnedOn)
  const name = (mid: string) => { const x = members?.find(y => y.id === mid); return x ? `${x.firstName} ${x.lastName}` : '' }

  return (
    <Card title={`${label(item.number)} ${item.name}`} actions={<button className="link" onClick={onBack}>Zurück</button>}>
      <dl className="facts">
        <dt>Zustand</dt><dd><Badge tone={cond[item.condition]?.[1]}>{cond[item.condition]?.[0]}</Badge></dd>
        {item.location && <><dt>Standort</dt><dd>{item.location}</dd></>}
        {item.serialNumber && <><dt>Seriennr.</dt><dd>{item.serialNumber}</dd></>}
        {item.value != null && <><dt>Wert</dt><dd>{eur(item.value)}</dd></>}
        {item.nextCheckDue && <><dt>Nächste Prüfung</dt><dd>{date(item.nextCheckDue)}</dd></>}
      </dl>
      <button className="link" onClick={() => openFile(`/api/inventory/${item.id}/label.png`)}>QR-Etikett als Bilddatei öffnen</button>
      <h3>Foto</h3>
      {item.photoKey && (photo
        ? <img className="item-photo" src={photo} alt={item.name} />
        : <button className="link" onClick={() => openFile(photoUrl(item))}>Foto öffnen</button>)}
      <div className="row">
        <label className="button secondary">
          {item.photoKey ? 'Foto ersetzen' : 'Foto aufnehmen oder wählen'}
          <input type="file" accept="image/*" capture="environment" hidden disabled={busy} onChange={e => {
            const file = e.target.files?.[0]
            e.target.value = ''
            if (file) run(() => uploadPhoto(`/api/inventory/${item.id}/photo`, file))
          }} />
        </label>
        {item.photoKey && <button className="secondary" disabled={busy} onClick={() => {
          if (confirm('Foto wirklich löschen?')) run(() => deletePhoto(`/api/inventory/${item.id}/photo`))
        }}>Foto löschen</button>}
      </div>
      <h3>Verleih</h3>
      {openLoan ? <>
        <p>Verliehen an {name(openLoan.memberId)} seit {date(openLoan.lentOn)}, Rückgabe bis {date(openLoan.dueOn)}.</p>
        <div className="row">
          <select value={ret} onChange={e => setRet(e.target.value)}><option value="Good">gut</option><option value="Worn">abgenutzt</option><option value="Defective">defekt</option></select>
          <button disabled={busy} onClick={() => run(() => api.post(`/api/inventory/${id}/return`, { condition: ret }))}>Zurückgegeben</button>
        </div>
      </> : <div className="row">
        <select value={memberId} onChange={e => setMemberId(e.target.value)}><option value="">Mitglied …</option>
          {(members ?? []).map(x => <option key={x.id} value={x.id}>{x.firstName} {x.lastName}</option>)}</select>
        <input type="date" value={dueOn} min={today()} onChange={e => setDueOn(e.target.value)} />
        <button disabled={busy || !memberId || !dueOn} onClick={() => run(() => api.post(`/api/inventory/${id}/lend`, { memberId, dueOn }))}>Verleihen</button>
      </div>}
      <h3>Wartung</h3>
      <div className="row">
        <input placeholder="Was wurde gemacht?" value={m.text} onChange={e => setM({ ...m, text: e.target.value })} />
        <label className="muted">Nächste Prüfung <input type="date" value={m.next} onChange={e => setM({ ...m, next: e.target.value })} /></label>
        <button className="secondary" disabled={busy || !m.text} onClick={() => run(async () => {
          await api.post(`/api/inventory/${id}/maintenance`, { date: today(), text: m.text, nextCheckDue: m.next || null }); setM({ text: '', next: '' })
        })}>Eintragen</button>
      </div>
      <ul>{maintenance.map(x => <li key={x.id}>{date(x.date)}: {x.text} <span className="muted">({x.by})</span></li>)}</ul>
      <ul>{loans.filter(l => l.returnedOn).map(l => <li key={l.id} className="muted">{name(l.memberId)}: {date(l.lentOn)} bis {date(l.returnedOn)}</li>)}</ul>
      <ErrorBox error={actionError} />
    </Card>
  )
}
