import { useState } from 'react'
import { api, today } from '../api'
import type { Item } from '../pages/Inventory'
import type { Member } from '../pages/Members'
import { ErrorBox, Field, useAction } from '../ui'

/** New item or changes to an existing one (UC-I-01). */
export default function ItemForm({ item, members, onCancel, onDone }: { item: Item | null; members: Member[]; onCancel: () => void; onDone: () => void }) {
  const [f, setF] = useState({
    name: item?.name ?? '', category: item?.category ?? '', serialNumber: item?.serialNumber ?? '', location: item?.location ?? '', value: item?.value?.toString() ?? '',
    purchaseDate: item?.purchaseDate ?? '', responsibleMemberId: item?.responsibleMemberId ?? '', notes: item?.notes ?? '', nextCheckDue: item?.nextCheckDue ?? '', condition: item?.condition ?? 'Good',
  })
  const [run, error, busy] = useAction(onDone)
  const set = (key: keyof typeof f) => (e: { target: { value: string } }) => setF({ ...f, [key]: e.target.value })
  // Somebody who has left stays selectable only where the item already names them.
  const people = members.filter(m => m.status === 'Active' || m.id === item?.responsibleMemberId)

  return (
    <form onSubmit={e => {
      e.preventDefault()
      const { condition, ...rest } = f
      const body = {
        ...rest, value: f.value === '' ? null : +f.value, purchaseDate: f.purchaseDate || null, responsibleMemberId: f.responsibleMemberId || null, nextCheckDue: f.nextCheckDue || null,
      }
      void run(() => item ? api.put(`/api/inventory/${item.id}`, { ...body, condition }) : api.post('/api/inventory', body))
    }}>
      <div className="grid2">
        <Field label="Bezeichnung"><input required maxLength={200} value={f.name} onChange={set('name')} /></Field>
        <Field label="Kategorie"><input maxLength={100} value={f.category} onChange={set('category')} /></Field>
        <Field label="Seriennummer"><input maxLength={100} value={f.serialNumber} onChange={set('serialNumber')} /></Field>
        <Field label="Standort"><input maxLength={200} value={f.location} onChange={set('location')} /></Field>
        <Field label="Wert"><input type="number" step="0.01" min={0} value={f.value} onChange={set('value')} /></Field>
        <Field label="Kaufdatum"><input type="date" max={today()} value={f.purchaseDate} onChange={set('purchaseDate')} /></Field>
        <Field label="Verantwortlich"><select value={f.responsibleMemberId} onChange={set('responsibleMemberId')}>
          <option value="">niemand</option>
          {people.map(m => <option key={m.id} value={m.id}>{m.firstName} {m.lastName}{m.status !== 'Active' && ' (ausgetreten)'}</option>)}</select></Field>
        <Field label="Nächste Prüfung"><input type="date" value={f.nextCheckDue} onChange={set('nextCheckDue')} /></Field>
        {item && <Field label="Zustand"><select value={f.condition} onChange={set('condition')}>
          <option value="Good">gut</option><option value="Worn">abgenutzt</option><option value="Defective">defekt</option><option value="Retired">ausgemustert</option></select></Field>}
      </div>
      <Field label="Notizen"><textarea rows={3} maxLength={5000} value={f.notes} onChange={set('notes')} /></Field>
      {f.condition === 'Retired' && item?.condition !== 'Retired' && <p className="muted">Ausgemusterte Gegenstände bleiben in der Liste, können aber nicht mehr verliehen werden.</p>}
      <div className="row">
        <button disabled={busy || !f.name.trim()}>{item ? 'Änderungen speichern' : 'Anlegen'}</button>
        <button type="button" className="link" onClick={onCancel}>Abbrechen</button>
      </div>
      <ErrorBox error={error} />
    </form>
  )
}
