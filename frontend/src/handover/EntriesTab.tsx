import { useState } from 'react'
import { api } from '../api'
import type { Member } from '../pages/Members'
import { Badge, Card, ErrorBox, Field, useAction, useLoad } from '../ui'
import { kinds, type Entry } from './model'

type Form = { id: string | null; kind: string; name: string; holderIds: string[]; deputyId: string; keptAt: string; important: boolean }
const empty: Form = { id: null, kind: 'Account', name: '', holderIds: [], deputyId: '', keptAt: '', important: true }

/** What is entrusted to people: holders, deputy, where the access is kept. Never the secret itself. */
export default function EntriesTab() {
  const [entries, error, reload] = useLoad(() => api.get<Entry[]>('/api/handover/entries'))
  const [members] = useLoad(() => api.get<Member[]>('/api/members'))
  const [form, setForm] = useState<Form | null>(null)
  const [run, actionError, busy] = useAction(() => { setForm(null); reload() })
  const people = (members ?? []).filter(m => m.status === 'Active' || form?.holderIds.includes(m.id) || form?.deputyId === m.id)

  const edit = (e: Entry) => setForm({ id: e.id, kind: e.kind, name: e.name, holderIds: e.holders.map(h => h.id), deputyId: e.deputy?.id ?? '', keptAt: e.keptAt, important: e.important })
  const save = () => run(() => {
    const body = { kind: form!.kind, name: form!.name, holderIds: form!.holderIds, deputyId: form!.deputyId || null, keptAt: form!.keptAt, important: form!.important }
    return form!.id ? api.put(`/api/handover/entries/${form!.id}`, body) : api.post('/api/handover/entries', body)
  })

  return (
    <>
      <Card title="Anvertraut" actions={!form && <button onClick={() => setForm(empty)}>Eintrag erfassen</button>}>
        <p className="muted">Hier steht, wer wofür zuständig ist und wo der Zugang verwahrt wird. Passwörter, PINs und Wiederherstellungscodes gehören nicht hierher; die App hat dafür kein Feld. Leihgaben bleiben im Inventar.</p>
        <ErrorBox error={actionError ?? error} />
        {entries && entries.length === 0 && !form && <p className="muted">Noch nichts erfasst.</p>}
        {entries?.map(e => <div key={e.id} className="entry">
          <div className="row" style={{ justifyContent: 'space-between', alignItems: 'flex-start' }}>
            <div>
              <strong>{e.name}</strong> <Badge>{kinds[e.kind] ?? e.kindLabel}</Badge>
              {e.warning && <> <Badge tone={e.important || e.holderGone ? 'warn' : 'neutral'}>{e.warning}</Badge></>}
              <br />
              <span className="muted">Halter: {e.holders.map(h => h.name + (h.active ? '' : ' (nicht mehr im Verein)')).join(', ') || 'niemand'}</span><br />
              <span className="muted">Vertretung: {e.deputy ? e.deputy.name : 'keine'}</span><br />
              <span className="muted">Verwahrt: {e.keptAt}</span>
            </div>
            <div className="row">
              <button className="secondary" onClick={() => edit(e)}>Ändern</button>
              <button className="link" disabled={busy} onClick={() => confirm(`„${e.name}“ aus der Liste entfernen?`) && run(() => api.del(`/api/handover/entries/${e.id}`))}>Entfernen</button>
            </div>
          </div>
        </div>)}
      </Card>
      {form && <Card title={form.id ? 'Eintrag ändern' : 'Eintrag erfassen'}>
        <div className="notice"><p>Keine Passwörter, PINs oder Wiederherstellungscodes eintragen. Nur angeben, wo der Zugang verwahrt wird, zum Beispiel „Passwortmanager des Vereins“.</p></div>
        <Field label="Art"><select value={form.kind} onChange={e => setForm({ ...form, kind: e.target.value })}>
          {Object.entries(kinds).map(([k, v]) => <option key={k} value={k}>{v}</option>)}</select></Field>
        <Field label="Bezeichnung"><input value={form.name} maxLength={200} onChange={e => setForm({ ...form, name: e.target.value })} placeholder="z. B. Girokonto, Domain, Vereinsschlüssel" /></Field>
        <fieldset>
          <legend>Halter (mindestens eine Person)</legend>
          {people.map(m => <label key={m.id} className="check"><input type="checkbox" checked={form.holderIds.includes(m.id)} disabled={form.deputyId === m.id}
            onChange={e => setForm({ ...form, holderIds: e.target.checked ? [...form.holderIds, m.id] : form.holderIds.filter(x => x !== m.id) })} /> {m.firstName} {m.lastName}</label>)}
        </fieldset>
        <Field label="Vertretung"><select value={form.deputyId} onChange={e => setForm({ ...form, deputyId: e.target.value })}>
          <option value="">keine</option>{people.filter(m => !form.holderIds.includes(m.id)).map(m => <option key={m.id} value={m.id}>{m.firstName} {m.lastName}</option>)}</select></Field>
        <Field label="Wo wird der Zugang verwahrt?"><input value={form.keptAt} maxLength={300} onChange={e => setForm({ ...form, keptAt: e.target.value })} placeholder="z. B. Passwortmanager des Vereins" /></Field>
        <label className="check"><input type="checkbox" checked={form.important} onChange={e => setForm({ ...form, important: e.target.checked })} /> Wichtiger Zugang (Warnung, wenn nur eine Person ihn hat)</label>
        <ErrorBox error={actionError} />
        <div className="row"><button disabled={busy} onClick={save}>Speichern</button><button className="secondary" onClick={() => setForm(null)}>Abbrechen</button></div>
      </Card>}
    </>
  )
}
