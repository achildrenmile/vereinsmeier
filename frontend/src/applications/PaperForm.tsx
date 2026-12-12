import { useState, type FormEvent } from 'react'
import { api, publicRequest } from '../api'
import { Card, ErrorBox, useAction, useLoad } from '../ui'
import ApplicationFields from './Fields'
import { emptyDraft, toRequest, type ApplicationForm, type Draft } from './model'

/** Entry of a signed paper form: no confirmation mail, ready for the decision at once. */
export default function PaperForm({ onSaved, onCancel }: { onSaved: (id?: string) => void; onCancel: () => void }) {
  const [form, loadError] = useLoad(() => publicRequest<ApplicationForm>('GET', '/api/applications/form'))
  const [draft, setDraft] = useState<Draft>(emptyDraft)
  const [run, error, busy] = useAction()

  const submit = (e: FormEvent) => {
    e.preventDefault()
    if (form) run(async () => {
      const saved = await api.post<{ id?: string } | null>('/api/membership-applications', toRequest(draft, form))
      onSaved(saved?.id)
    })
  }

  return (
    <Card title="Papierantrag erfassen" actions={<button className="link" onClick={onCancel}>Abbrechen</button>}>
      <ErrorBox error={loadError} />
      {form && <form className="application" onSubmit={submit}>
        <p className="muted">Für unterschriebene Anträge auf Papier. Es geht keine Bestätigungsmail hinaus, der Antrag ist sofort bereit zur Entscheidung. Felder mit * sind Pflichtfelder.</p>
        <ApplicationFields paper form={form} draft={draft} onChange={patch => setDraft(d => ({ ...d, ...patch }))} />
        <ErrorBox error={error} />
        <button type="submit" disabled={busy}>Antrag speichern</button>
      </form>}
    </Card>
  )
}
