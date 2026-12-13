import { api, date } from '../api'
import { bodyLabel } from '../governance/model'
import { Field, useLoad } from '../ui'
import type { Resolution } from './model'

/** Adopted resolutions, optionally of one body. */
export function AdoptedResolution({ body, value, onChange, label }: { body?: 'GeneralAssembly' | 'Praesidium'; value: string; onChange: (id: string, r?: Resolution) => void; label?: string }) {
  const [list] = useLoad(() => api.get<Resolution[]>('/api/resolutions?historic=true'))
  const usable = (list ?? []).filter(r => r.outcome === 'Adopted' && (!body || r.body === body))
  return (
    <>
      <Field label={label ?? (body ? `Beschluss (${bodyLabel(body)})` : 'Beschluss')}>
        <select value={value} onChange={e => onChange(e.target.value, usable.find(r => r.id === e.target.value))}>
          <option value="">bitte wählen</option>{usable.map(r => <option key={r.id} value={r.id}>{r.label} {r.title} ({date(r.date)})</option>)}
        </select>
      </Field>
      {list && usable.length === 0 && <p className="muted">Es gibt keinen passenden angenommenen Beschluss. Bitte zuerst unter „Sitzungen“ oder „Beschlüsse“ erfassen.</p>}
    </>
  )
}
