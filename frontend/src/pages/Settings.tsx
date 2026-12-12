import { useState } from 'react'
import { api, date } from '../api'
import { getConfig, logoUrl } from '../config'
import { typeLabel } from '../memberTypes'
import { Card, ErrorBox, Field, useAction, useLoad } from '../ui'
import MailOutbox from './MailOutbox'

type FeeCategory = { key: string; label: string; amount: number; maxAge: number | null; requiresProof: boolean; fallbackKey: string }
type DunningLevel = { level: number; daysAfterDue: number; label: string; text: string | null }
type Templates = {
  feeNoticeSubject: string; feeNoticeBody: string
  dunningSubject: string; dunningBody: string
  loanReminderSubject: string; loanReminderBody: string
  acceptanceSubject: string; acceptanceBody: string
  rejectionSubject: string; rejectionBody: string
}
type ApplicationOptions = {
  frameworkResolution: string | null; statutesUrl: string | null; privacyUrl: string | null
  textVersion: string; statutesText: string; privacyText: string; photoText: string
  confirmationDays: number; paymentReminderDays: number; paymentLapseDays: number; closedRetentionMonths: number; onboardingReminderDays: number
}
type Course = { name: string; fee: number; startsOn: string | null }
type TypeRule = { decidedBy: string; canVote: boolean; paysFee: boolean }
type TypeRules = { supporting: TypeRule; ordinary: TypeRule; honorary: TypeRule }
type AuditorSettings = { termYears: number; reminderDays: number; changeHintAfterTerms: number }
type CircularMailSettings = { replyTo: string | null; recipientRetentionMonths: number; consentText: string; consentTextVersion: string }
type Settings = {
  name: string; iban: string; bic: string | null; approvalThreshold: number
  feeCategories: FeeCategory[]; dunningLevels: DunningLevel[]; mailTemplates: Templates
  application: ApplicationOptions; course: Course | null
  memberTypes: TypeRules; auditors: AuditorSettings; circularMail: CircularMailSettings
  overridden: boolean; updatedAt: string | null; updatedBy: string | null
  placeholders: Record<string, string[]>
}

/** Same check as the server (ISO 13616, mod 97), for immediate feedback while typing. */
function ibanValid(value: string) {
  const s = value.replace(/\s/g, '').toUpperCase()
  if (!/^[A-Z]{2}\d{2}[A-Z0-9]{11,30}$/.test(s)) return false
  let rest = 0
  for (const ch of s.slice(4) + s.slice(0, 4)) {
    const v = /\d/.test(ch) ? ch : String(ch.charCodeAt(0) - 55)
    for (const d of v) rest = (rest * 10 + +d) % 97
  }
  return rest === 1
}

const templateFields: [keyof Templates, string, string][] = [
  ['feeNoticeSubject', 'Vorschreibung – Betreff', 'FeeNotice'],
  ['feeNoticeBody', 'Vorschreibung – Text', 'FeeNotice'],
  ['dunningSubject', 'Mahnung – Betreff', 'Dunning'],
  ['dunningBody', 'Mahnung – Text', 'Dunning'],
  ['loanReminderSubject', 'Rückgabe-Erinnerung – Betreff', 'LoanReminder'],
  ['loanReminderBody', 'Rückgabe-Erinnerung – Text', 'LoanReminder'],
  ['acceptanceSubject', 'Aufnahme – Betreff', 'Acceptance'],
  ['acceptanceBody', 'Aufnahme – Text', 'Acceptance'],
  ['rejectionSubject', 'Ablehnung – Betreff', 'Rejection'],
  ['rejectionBody', 'Ablehnung – Text', 'Rejection'],
]

const declarationFields: ['statutesText' | 'privacyText' | 'photoText', string][] = [
  ['statutesText', 'Erklärung Statuten (Pflicht)'],
  ['privacyText', 'Erklärung Datenschutz (Pflicht)'],
  ['photoText', 'Einwilligung Fotos (freiwillig)'],
]
const dayFields: ['confirmationDays' | 'paymentReminderDays' | 'paymentLapseDays' | 'closedRetentionMonths' | 'onboardingReminderDays', string][] = [
  ['confirmationDays', 'Bestätigungslink gültig (Tage)'],
  ['paymentReminderDays', 'Zahlungserinnerung nach (Tagen)'],
  ['paymentLapseDays', 'Aufnahme verfällt ohne Zahlung nach (Tagen)'],
  ['closedRetentionMonths', 'Abgelehnte und verfallene Anträge löschen nach (Monaten)'],
  ['onboardingReminderDays', 'Erinnerung an offene Onboarding-Punkte nach (Tagen)'],
]

const typeRules: [keyof TypeRules, string][] = [['supporting', 'Supporting'], ['ordinary', 'Ordinary'], ['honorary', 'Honorary']]

export default function Settings() {
  const [loaded, error, reload] = useLoad(() => api.get<Settings>('/api/settings'))
  const [edited, setS] = useState<Settings | null>(null)
  const s = edited ?? loaded
  const [msg, setMsg] = useState<string | null>(null)
  const [run, actionError, busy] = useAction(reload)

  if (!s) return <ErrorBox error={error} />
  const set = (patch: Partial<Settings>) => { setS({ ...s, ...patch }); setMsg(null) }
  const setCat = (i: number, patch: Partial<FeeCategory>) => set({ feeCategories: s.feeCategories.map((c, j) => (j === i ? { ...c, ...patch } : c)) })
  const setLevel = (i: number, patch: Partial<DunningLevel>) => set({ dunningLevels: s.dunningLevels.map((l, j) => (j === i ? { ...l, ...patch } : l)) })
  const setApp = (patch: Partial<ApplicationOptions>) => set({ application: { ...s.application, ...patch } })
  const textsChanged = loaded != null && declarationFields.some(([k]) => loaded.application[k] !== s.application[k]) && loaded.application.textVersion === s.application.textVersion
  const setCircular = (patch: Partial<CircularMailSettings>) => set({ circularMail: { ...s.circularMail, ...patch } })
  const consentChanged = loaded != null && loaded.circularMail.consentText !== s.circularMail.consentText && loaded.circularMail.consentTextVersion === s.circularMail.consentTextVersion
  const ibanOk = ibanValid(s.iban)
  const branding = getConfig()
  const logo = logoUrl()

  const save = () => run(async () => {
    const { overridden: _o, updatedAt: _u, updatedBy: _b, placeholders: _p, ...input } = s
    const saved = await api.put<Settings>('/api/settings', input)
    setS(saved)
    setMsg('Gespeichert. Die Änderungen gelten ab sofort für Vorschreibungen, Mahnungen, Kassa und neue Anträge.')
  })

  return (
    <>
      <Card title="Einstellungen">
        <p className="muted">
          {s.overridden
            ? `Zuletzt geändert am ${date(s.updatedAt)} von ${s.updatedBy}. Jede Änderung wird im Änderungsprotokoll festgehalten.`
            : 'Derzeit gelten die Werte aus der Konfiguration. Beim Speichern werden sie hier übernommen und überschreiben die Konfiguration.'}
        </p>
        <div className="grid2">
          <Field label="Vereinsname"><input value={s.name} onChange={e => set({ name: e.target.value })} /></Field>
          <Field label="Freigabegrenze Ausgaben (€, Vier-Augen-Prinzip)">
            <input type="number" min="0" step="0.01" value={s.approvalThreshold} onChange={e => set({ approvalThreshold: +e.target.value })} />
          </Field>
          <Field label="IBAN">
            <input value={s.iban} onChange={e => set({ iban: e.target.value })} aria-invalid={!ibanOk} autoComplete="off" />
            {!ibanOk && <span className="error">IBAN ungültig (Prüfziffer oder Format).</span>}
          </Field>
          <Field label="BIC (optional)"><input value={s.bic ?? ''} onChange={e => set({ bic: e.target.value || null })} autoComplete="off" /></Field>
        </div>
      </Card>

      <Card title="Beitragskategorien" actions={<button className="secondary" onClick={() => set({
        feeCategories: [...s.feeCategories, { key: '', label: '', amount: 0, maxAge: null, requiresProof: false, fallbackKey: 'single' }],
      })}>Kategorie hinzufügen</button>}>
        {s.feeCategories.map((c, i) => (
          <fieldset key={i} className="card">
            <div className="grid3">
              <Field label="Schlüssel"><input value={c.key} onChange={e => setCat(i, { key: e.target.value })} /></Field>
              <Field label="Bezeichnung"><input value={c.label} onChange={e => setCat(i, { label: e.target.value })} /></Field>
              <Field label="Jahresbeitrag (€)"><input type="number" min="0" step="0.01" value={c.amount} onChange={e => setCat(i, { amount: +e.target.value })} /></Field>
              <Field label="Höchstalter (leer = keines)">
                <input type="number" min="0" value={c.maxAge ?? ''} onChange={e => setCat(i, { maxAge: e.target.value === '' ? null : +e.target.value })} />
              </Field>
              <Field label="Ersatzkategorie">
                <select value={c.fallbackKey === c.key ? c.key : c.fallbackKey} onChange={e => setCat(i, { fallbackKey: e.target.value })}>
                  {/* Pointing to itself means: no replacement, the category stays. */}
                  <option value={c.key}>— keine —</option>
                  {s.feeCategories.filter(x => x.key && x.key !== c.key).map(x => <option key={x.key} value={x.key}>{x.label || x.key}</option>)}
                  {c.fallbackKey !== c.key && !s.feeCategories.some(x => x.key === c.fallbackKey) && <option value={c.fallbackKey}>{c.fallbackKey} (unbekannt)</option>}
                </select>
              </Field>
              <label className="check"><input type="checkbox" checked={c.requiresProof} onChange={e => setCat(i, { requiresProof: e.target.checked })} />Nachweis nötig</label>
            </div>
            <button className="link" onClick={() => set({ feeCategories: s.feeCategories.filter((_, j) => j !== i) })}>Entfernen</button>
          </fieldset>
        ))}
      </Card>

      <Card title="Mitgliedsarten">
        <p className="muted">Maßgeblich sind die Statuten. Ein Wechsel der Art braucht einen Beschluss des angegebenen Organs; entscheidet über eine der beiden Arten die Generalversammlung, gilt das für das Verleihen und das Zurücknehmen.</p>
        {typeRules.map(([key, type]) => {
          const rule = s.memberTypes[key]
          const setRule = (patch: Partial<TypeRule>) => set({ memberTypes: { ...s.memberTypes, [key]: { ...rule, ...patch } } })
          return (
            <fieldset key={key} className="card">
              <legend>{typeLabel(type)}</legend>
              <div className="grid3">
                <Field label="Beschluss durch"><select value={rule.decidedBy} onChange={e => setRule({ decidedBy: e.target.value })}>
                  <option value="Praesidium">Präsidium</option><option value="GeneralAssembly">Generalversammlung</option></select></Field>
                <label className="check"><input type="checkbox" checked={rule.canVote} onChange={e => setRule({ canVote: e.target.checked })} />Stimmrecht in der Generalversammlung</label>
                <label className="check"><input type="checkbox" checked={rule.paysFee} onChange={e => setRule({ paysFee: e.target.checked })} />zahlt Mitgliedsbeitrag</label>
              </div>
            </fieldset>
          )
        })}
      </Card>

      <Card title="Rechnungsprüfer/innen">
        <div className="grid3">
          <Field label="Funktionsperiode laut Statuten (Jahre)"><input type="number" min="1" max="20" value={s.auditors.termYears} onChange={e => set({ auditors: { ...s.auditors, termYears: +e.target.value } })} /></Field>
          <Field label="Erinnerung vor dem Ende (Tage)"><input type="number" min="1" max="365" value={s.auditors.reminderDays} onChange={e => set({ auditors: { ...s.auditors, reminderDays: +e.target.value } })} /></Field>
          <Field label="Wechsel anregen nach (Perioden in Folge, 0 = nie)"><input type="number" min="0" max="20" value={s.auditors.changeHintAfterTerms} onChange={e => set({ auditors: { ...s.auditors, changeHintAfterTerms: +e.target.value } })} /></Field>
        </div>
        <p className="muted">Fest vorgegeben durch das Vereinsgesetz: mindestens zwei Rechnungsprüfer/innen (§ 5 Abs. 5) und die Fristen für Abschluss und Prüfung (§ 21).</p>
      </Card>

      <Card title="Rundschreiben">
        <div className="grid2">
          <Field label="Antwortadresse (leer = Absenderadresse der App)"><input type="email" value={s.circularMail.replyTo ?? ''} onChange={e => setCircular({ replyTo: e.target.value || null })} /></Field>
          <Field label="Empfängerlisten löschen nach (Monaten)"><input type="number" min="1" max="120" value={s.circularMail.recipientRetentionMonths} onChange={e => setCircular({ recipientRetentionMonths: +e.target.value })} /></Field>
        </div>
        <Field label="Einwilligung zu Werbung (freiwillig, im Mitgliederbereich)"><textarea rows={4} value={s.circularMail.consentText} onChange={e => setCircular({ consentText: e.target.value })} /></Field>
        <Field label="Textversion der Einwilligung zu Werbung"><input value={s.circularMail.consentTextVersion} onChange={e => setCircular({ consentTextVersion: e.target.value })} /></Field>
        {consentChanged && <p className="warning">Der Text ist geändert. Bitte vergib eine neue Textversion. Frühere Einwilligungen behalten ihren Text.</p>}
      </Card>

      <Card title="Mahnstufen" actions={<button className="secondary" onClick={() => {
        const last = s.dunningLevels[s.dunningLevels.length - 1]
        set({ dunningLevels: [...s.dunningLevels, { level: (last?.level ?? 0) + 1, daysAfterDue: (last?.daysAfterDue ?? 0) + 14, label: '', text: null }] })
      }}>Stufe hinzufügen</button>}>
        {s.dunningLevels.map((l, i) => (
          <fieldset key={i} className="card">
            <div className="grid3">
              <Field label="Stufe"><input type="number" min="1" value={l.level} onChange={e => setLevel(i, { level: +e.target.value })} /></Field>
              <Field label="Tage nach Fälligkeit"><input type="number" min="1" value={l.daysAfterDue} onChange={e => setLevel(i, { daysAfterDue: +e.target.value })} /></Field>
              <Field label="Bezeichnung"><input value={l.label} onChange={e => setLevel(i, { label: e.target.value })} /></Field>
            </div>
            <Field label="Eigener Mailtext (leer = Standardtext Mahnung)">
              <textarea rows={4} value={l.text ?? ''} onChange={e => setLevel(i, { text: e.target.value || null })} />
            </Field>
            <button className="link" onClick={() => set({ dunningLevels: s.dunningLevels.filter((_, j) => j !== i) })}>Entfernen</button>
          </fieldset>
        ))}
      </Card>

      <Card title="Online-Antrag">
        <Field label="Rahmenbeschluss, der die Aufnahme delegiert (Aktenzeichen, z. B. P-2026-001)">
          <input value={s.application.frameworkResolution ?? ''} onChange={e => setApp({ frameworkResolution: e.target.value || null })} />
        </Field>
        <p className="muted">Das Aktenzeichen wird bei jeder Entscheidung mitgespeichert. Ob der Beschluss vorliegt, prüft die App nicht.</p>
        <div className="grid2">
          <Field label="Link zu den Statuten"><input type="url" placeholder="https://" value={s.application.statutesUrl ?? ''} onChange={e => setApp({ statutesUrl: e.target.value || null })} /></Field>
          <Field label="Link zur Datenschutzinformation (gilt nur, solange unter „Datenschutz“ keine Version veröffentlicht ist)"><input type="url" placeholder="https://" value={s.application.privacyUrl ?? ''} onChange={e => setApp({ privacyUrl: e.target.value || null })} /></Field>
        </div>
        {declarationFields.map(([key, label]) => (
          <Field key={key} label={label}><textarea rows={3} value={s.application[key]} onChange={e => setApp({ [key]: e.target.value })} /></Field>
        ))}
        <Field label="Textversion (wird mit jeder Erklärung gespeichert)">
          <input value={s.application.textVersion} onChange={e => setApp({ textVersion: e.target.value })} />
        </Field>
        {textsChanged && <p className="error" role="alert">Du hast einen Erklärungstext geändert. Bitte vergib auch eine neue Textversion, damit nachvollziehbar bleibt, wer welchem Text zugestimmt hat.</p>}
        <div className="grid2">
          {dayFields.map(([key, label]) => (
            <Field key={key} label={label}><input type="number" min="1" value={s.application[key]} onChange={e => setApp({ [key]: +e.target.value })} /></Field>
          ))}
        </div>
      </Card>

      <Card title="Kurs">
        <Field label="Anmeldung im Mitgliedsantrag">
          <select value={s.course ? 'open' : 'none'} onChange={e => set({ course: e.target.value === 'open' ? loaded?.course ?? { name: '', fee: 0, startsOn: null } : null })}>
            <option value="none">kein Kurs offen</option>
            <option value="open">Kurs offen</option>
          </select>
        </Field>
        {s.course
          ? <div className="grid3">
            <Field label="Kursname"><input value={s.course.name} onChange={e => set({ course: { ...s.course!, name: e.target.value } })} /></Field>
            <Field label="Kursgebühr (€)"><input type="number" min="0" step="0.01" value={s.course.fee} onChange={e => set({ course: { ...s.course!, fee: +e.target.value } })} /></Field>
            <Field label="Beginn (optional)"><input type="date" value={s.course.startsOn ?? ''} onChange={e => set({ course: { ...s.course!, startsOn: e.target.value || null } })} /></Field>
          </div>
          : <p className="muted">Im Mitgliedsantrag erscheint keine Kursanmeldung.</p>}
      </Card>

      <Card title="Mailtexte">
        <p className="muted">Platzhalter in geschwungenen Klammern werden beim Versand ersetzt, z. B. {'{vorname}'}.</p>
        {templateFields.map(([key, label, kind]) => (
          <Field key={key} label={label}>
            {key.endsWith('Subject')
              ? <input value={s.mailTemplates[key]} onChange={e => set({ mailTemplates: { ...s.mailTemplates, [key]: e.target.value } })} />
              : <textarea rows={8} value={s.mailTemplates[key]} onChange={e => set({ mailTemplates: { ...s.mailTemplates, [key]: e.target.value } })} />}
            {!key.endsWith('Subject') && <span className="muted">Platzhalter: {(s.placeholders?.[kind] ?? []).map(p => `{${p}}`).join(' ')}</span>}
          </Field>
        ))}
      </Card>

      <Card>
        <ErrorBox error={actionError} />
        {msg && <p className="ok">{msg}</p>}
        <div className="row">
          <button disabled={busy || !ibanOk || textsChanged || consentChanged || (s.course != null && !s.course.name.trim())} onClick={save}>Speichern</button>
          <button className="secondary" disabled={busy} onClick={() => { setS(null); setMsg(null) }}>Verwerfen</button>
        </div>
      </Card>

      <Card title="Erscheinungsbild">
        <p className="muted">Logo und Farben kommen aus der Konfiguration der Web-App (config.json) und werden vom Betrieb gepflegt.</p>
        <dl className="facts">
          <dt>Anzeigename</dt><dd>{branding.clubName}</dd>
          <dt>Logo</dt><dd>{logo ? <img className="logo" src={logo} alt="" /> : '–'}</dd>
        </dl>
      </Card>

      <MailOutbox />
    </>
  )
}
