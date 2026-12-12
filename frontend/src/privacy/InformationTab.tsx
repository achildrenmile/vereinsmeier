import { useState } from 'react'
import { Link } from 'react-router-dom'
import { api, date } from '../api'
import { Card, ErrorBox, useAction, useLoad } from '../ui'
import { dateTime, type ConsentText, type InformationItem } from './model'
import { Area, ResolutionSelect } from './shared'

/** Versions of the privacy information and of the declaration texts (UC-P-05). */
export default function InformationTab() {
  const [list, error, reload] = useLoad(() => api.get<InformationItem[]>('/api/privacy/information'))
  const [texts, textsError] = useLoad(() => api.get<ConsentText[]>('/api/privacy/consent-texts'))
  const [draft, setDraft] = useState<string | null>(null)
  const [resolution, setResolution] = useState('')
  const [run, actionError, busy] = useAction()
  const current = list?.[0]
  const publish = () => run(async () => {
    await api.post('/api/privacy/information', { text: draft, resolutionId: resolution || null })
    setDraft(null)
    reload()
  })

  return (
    <>
      <Card title="Datenschutzinformation">
        <ErrorBox error={error ?? actionError} />
        {current ? <p>Veröffentlicht: <strong>Version {current.number}</strong> vom {date(current.publishedOn)}. <a href="/datenschutzinformation" target="_blank" rel="noopener">Öffentliche Seite ansehen</a></p>
          : <p>Noch keine Version veröffentlicht. Bis dahin verlinkt der Antrag die Adresse aus den Einstellungen.</p>}
        <p>Nach der Veröffentlichung verlinkt der Mitgliedsantrag die neue Version und speichert ihre Nummer mit der Erklärung. Frühere Erklärungen ändern sich nicht. Ob du Mitglieder über die Änderung informieren musst, entscheidet das Präsidium.</p>
        {draft == null ? <>
          <button disabled={busy} onClick={() => run(async () => setDraft((await api.get<{ text: string }>('/api/privacy/information/draft')).text))}>Entwurf aus dem Verzeichnis erstellen</button>
          {current && <button className="secondary" onClick={() => setDraft(current.text)}>Aktuellen Text bearbeiten</button>}
        </> : <>
          <p className="notice">Der Entwurf ist noch nicht gespeichert. Lies ihn vollständig durch und ergänze die markierten Stellen.</p>
          <Area rows={22} label="Text" value={draft} onChange={setDraft} />
          <ResolutionSelect value={resolution} onChange={setResolution} />
          <button disabled={busy} onClick={publish}>Als neue Version veröffentlichen</button>
          <button className="secondary" onClick={() => setDraft(null)}>Verwerfen</button>
        </>}
        {list?.map(i => <details key={i.number} className="entry">
          <summary>Version {i.number} vom {date(i.publishedOn)}, {i.publishedBy}{i.resolutionLabel && ` (Beschluss ${i.resolutionLabel})`}, {i.declarations === 1 ? '1 Erklärung' : `${i.declarations} Erklärungen`}</summary>
          <div className="legal-text">{i.text}</div>
        </details>)}
      </Card>
      <Card title="Erklärungstexte">
        <p>Die Texte zu Statuten, Datenschutz und Fotos änderst du in den <Link to="/einstellungen">Einstellungen</Link>. Jede Fassung bleibt hier lesbar.</p>
        <ErrorBox error={textsError} />
        {texts?.length === 0 && <p className="muted">Noch keine Fassung aufgezeichnet. Das geschieht beim nächsten Speichern der Einstellungen.</p>}
        {texts?.map(t => <details key={t.id} className="entry">
          <summary>Textversion {t.version} <span className="muted">(aufgezeichnet am {dateTime(t.recordedAt)})</span></summary>
          <dl className="facts"><dt>Statuten</dt><dd>{t.statutesText}</dd><dt>Datenschutz</dt><dd>{t.privacyText}</dd><dt>Fotos</dt><dd>{t.photoText}</dd></dl>
        </details>)}
      </Card>
    </>
  )
}
