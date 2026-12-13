import { useEffect, useState } from 'react'
import { Link } from 'react-router-dom'
import { api, date } from '../api'
import { webBranding } from '../config'
import { typeLabel } from '../memberTypes'
import type { OfficeSettings } from '../offices/model'
import { OfficeSettingsCard } from '../offices/Panels'
import StatuteSettingsCard, { type StatuteSettings } from '../governance/StatuteSettingsCard'
import { Badge, Card, ErrorBox, Field, useAction, useLoad } from '../ui'
import MailOutbox from './MailOutbox'

type FeeCategory = { key: string; label: string; amount: number; maxAge: number | null; requiresProof: boolean; fallbackKey: string }
type DunningLevel = { level: number; monthsAfterDue: number; daysAfterDue: number; label: string; text: string | null }
type Templates = {
  feeNoticeSubject: string; feeNoticeBody: string
  dunningSubject: string; dunningBody: string
  loanReminderSubject: string; loanReminderBody: string
  acceptanceSubject: string; acceptanceBody: string
  rejectionSubject: string; rejectionBody: string
}
type ApplicationOptions = {
  onlineOpen: boolean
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
  memberTypes: TypeRules; auditors: AuditorSettings; offices: OfficeSettings; circularMail: CircularMailSettings; tasks: { retentionMonths: number }; statutes: StatuteSettings; fixedQuorum: number | null
  overridden: boolean; updatedAt: string | null; updatedBy: string | null
  placeholders: Record<string, string[]>; warnings?: string[] | null
  /** Default reminder periods while the saved ones differ and nobody has answered the hint. */
  dunningSuggestion?: DunningLevel[] | null
  branding: BrandingStatus | null
  openingChecks?: OpeningCheck[] | null
}
/** What should be ready before the online application opens; `blocks`: it cannot be opened without it. */
type OpeningCheck = { key: string; text: string; done: boolean; blocks: boolean; link: string | null }
type LogoState = 'None' | 'Ok' | 'Missing' | 'Unreadable' | 'OutsideDirectory' | 'TooSmall' | 'WrongFormat'
type BrandingImage = { file: string | null; source: 'settings' | 'branding' | 'none'; state: LogoState; width: number | null; height: number | null; mailTooLarge: boolean }
type BrandingStatus = {
  directory: string | null; configFound: boolean; clubName: string | null; logoFile: string | null
  logoSource: 'settings' | 'branding' | 'none'; logo: LogoState; logoWidth: number | null; logoHeight: number | null
  emblem: BrandingImage; logoMailTooLarge: boolean
  primaryColor: string | null; colorSource: 'settings' | 'branding' | 'none'
  imprintUrl: string | null; privacyUrl: string | null; problems: string[]
}

/** Logo and emblem: PNG or JPEG for both (WEBP and SVG work in the web app, but not in PDFs). Recommended: 1024 px. */
const imageTexts = (what: string): Record<LogoState, string> => ({
  None: `Kein ${what} eingerichtet.`,
  Ok: `${what}: in Ordnung.`,
  Missing: `Die Datei für das ${what} fehlt. PDFs und Mails zeigen es nicht.`,
  Unreadable: `Die Datei für das ${what} ist nicht lesbar (erwartet: PNG oder JPEG bis 5 MB). PDFs und Mails zeigen es nicht.`,
  OutsideDirectory: `Der Pfad für das ${what} liegt nicht im vorgesehenen Ordner des Betreibers und wird nicht verwendet.`,
  TooSmall: `Das ${what} ist zu klein für ein scharfes PDF und hochauflösende Bildschirme (mindestens 256 Pixel, empfohlen 1024 Pixel).`,
  WrongFormat: `Das ${what} hat ein Format, das PDFs nicht darstellen können (z. B. WEBP oder SVG). Bitte PNG oder JPEG verwenden; PDFs und Mails zeigen es sonst nicht.`,
})
const logoTexts = imageTexts('Logo'), emblemTexts = imageTexts('Wappen bzw. Emblem')
const sourceTexts = { settings: 'vom Betreiber festgelegt', branding: 'vom Betreiber hinterlegt', none: 'nicht eingerichtet' }

/** Reports whether the logo of the web app loads and is large enough (SVG has no pixel size). */
function useWebLogoProblem(src: string | null, what = 'Logo', tall = false) {
  const [problem, setProblem] = useState<string | null>(null)
  useEffect(() => {
    setProblem(null)
    if (!src) return
    const img = new Image()
    img.onerror = () => setProblem(`Das ${what} der Web-App lässt sich nicht laden.`)
    img.onload = () => {
      if (!/\.svg(\?|$)/i.test(src) && (tall ? img.naturalHeight : Math.min(img.naturalWidth, img.naturalHeight)) < 256)
        setProblem(`Das ${what} der Web-App ist nur ${img.naturalWidth} × ${img.naturalHeight} Pixel groß; nötig sind mindestens 256 Pixel, empfohlen sind 1024 Pixel.`)
    }
    img.src = src
  }, [src])
  return problem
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

const missingImprint = (problem: string) => problem.startsWith('Impressum fehlt')

const typeRules: [keyof TypeRules, string][] = [['supporting', 'Supporting'], ['ordinary', 'Ordinary'], ['honorary', 'Honorary']]

export default function Settings() {
  const [loaded, error, reload] = useLoad(() => api.get<Settings>('/api/settings'))
  const [edited, setS] = useState<Settings | null>(null)
  const s = edited ?? loaded
  const [msg, setMsg] = useState<string | null>(null)
  const [run, actionError, busy] = useAction(reload)

  const web = webBranding()
  const logoProblem = useWebLogoProblem(web.logo)
  const emblemProblem = useWebLogoProblem(web.emblem, 'Wappen', true)

  if (!s) return <ErrorBox error={error} />
  const set = (patch: Partial<Settings>) => { setS({ ...s, ...patch }); setMsg(null) }
  const setCat = (i: number, patch: Partial<FeeCategory>) => set({ feeCategories: s.feeCategories.map((c, j) => (j === i ? { ...c, ...patch } : c)) })
  const setLevel = (i: number, patch: Partial<DunningLevel>) => set({ dunningLevels: s.dunningLevels.map((l, j) => (j === i ? { ...l, ...patch } : l)) })
  const setApp = (patch: Partial<ApplicationOptions>) => set({ application: { ...s.application, ...patch } })
  const textsChanged = loaded != null && declarationFields.some(([k]) => loaded.application[k] !== s.application[k]) && loaded.application.textVersion === s.application.textVersion
  const setCircular = (patch: Partial<CircularMailSettings>) => set({ circularMail: { ...s.circularMail, ...patch } })
  const consentChanged = loaded != null && loaded.circularMail.consentText !== s.circularMail.consentText && loaded.circularMail.consentTextVersion === s.circularMail.consentTextVersion
  const ibanOk = ibanValid(s.iban)
  const b = s.branding
  // The framework resolution is on this page: what is typed here counts at once.
  const checks = (s.openingChecks ?? []).map(c => c.key === 'framework' ? { ...c, done: !!s.application.frameworkResolution?.trim() } : c)
  const cannotOpen = !loaded?.application.onlineOpen && !s.application.onlineOpen && checks.some(c => c.blocks && !c.done)

  const save = () => run(async () => {
    const { overridden: _o, updatedAt: _u, updatedBy: _b, placeholders: _p, branding: _br, warnings: _w, openingChecks: _oc, ...input } = s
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
          <Field label="Freigabegrenze Ausgaben (€)">
            <input type="number" min="0" step="0.01" value={s.approvalThreshold} onChange={e => set({ approvalThreshold: +e.target.value })} />
          </Field>
          <Field label="IBAN">
            <input value={s.iban} onChange={e => set({ iban: e.target.value })} aria-invalid={!ibanOk} autoComplete="off" />
            {!ibanOk && <span className="error">IBAN ungültig (Prüfziffer oder Format).</span>}
          </Field>
          <Field label="BIC (optional)"><input value={s.bic ?? ''} onChange={e => set({ bic: e.target.value || null })} autoComplete="off" /></Field>
        </div>
        <p className="muted">Ausgaben über der Freigabegrenze bleiben ein Entwurf, bis eine andere Person sie freigibt (Vier-Augen-Prinzip).</p>
      </Card>

      <Card title="Beitragskategorien" actions={<button className="secondary" onClick={() => set({
        feeCategories: [...s.feeCategories, { key: '', label: '', amount: 0, maxAge: null, requiresProof: false, fallbackKey: 'single' }],
      })}>Kategorie hinzufügen</button>}>
        <p className="muted">Der Schlüssel ist der Kurzname einer Kategorie, über den Mitglieder und Ersatzkategorien auf sie verweisen; ändere ihn nicht mehr, wenn die Kategorie schon vergeben ist. Wer das Höchstalter überschreitet oder den Nachweis nicht mehr hat, zahlt den Beitrag der Ersatzkategorie. „keine“ geht nur bei Kategorien ohne Höchstalter und ohne Nachweis.</p>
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

      <OfficeSettingsCard value={s.offices} onChange={offices => set({ offices })} />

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

      <Card title="Aufgaben">
        <Field label="Erledigte und entfallene Aufgaben ohne Beschluss löschen nach (Monaten)"><input type="number" min="1" max="120" value={s.tasks.retentionMonths} onChange={e => set({ tasks: { retentionMonths: +e.target.value } })} /></Field>
        <p className="muted">Aufgaben zu einem Beschluss bleiben beim Beschluss.</p>
      </Card>

      <Card title="Mahnstufen" actions={<button className="secondary" onClick={() => {
        const last = s.dunningLevels[s.dunningLevels.length - 1]
        set({ dunningLevels: [...s.dunningLevels, { level: (last?.level ?? 0) + 1, monthsAfterDue: last?.monthsAfterDue ?? 0, daysAfterDue: (last?.daysAfterDue ?? 0) + 14, label: '', text: null }] })
      }}>Stufe hinzufügen</button>}>
        <p className="muted">Die Erinnerungen gehen täglich von selbst hinaus. Monate sind Kalendermonate: ein Monat nach dem 31. Jänner ist der letzte Februartag. Die nächste Stufe kommt frühestens zwei Wochen nach der vorigen, außer hier ist ein kürzerer Abstand eingestellt.</p>
        {s.dunningSuggestion && !s.statutes.dunningHintDone && <div className="notice">
          <p>Vorschlag: 1. Erinnerung nach 1 Monat, dann die 2. nach weiteren 14 Tagen. Bei euch sind andere Fristen gespeichert, und sie gelten weiter.</p>
          <div className="row">
            <button type="button" onClick={() => set({
              dunningLevels: s.dunningSuggestion!.map(n => { const old = s.dunningLevels.find(l => l.level === n.level); return { ...n, label: old?.label ?? n.label, text: old?.text ?? null } }),
              statutes: { ...s.statutes, dunningHintDone: true },
            })}>Vorschlag übernehmen</button>
            <button type="button" className="link" onClick={() => set({ statutes: { ...s.statutes, dunningHintDone: true } })}>Nicht mehr anzeigen</button>
          </div>
          <p className="muted">Gilt erst, wenn du unten speicherst.</p>
        </div>}
        {s.dunningLevels.map((l, i) => (
          <fieldset key={i} className="card">
            <div className="grid2">
              <Field label="Stufe"><input type="number" min="1" value={l.level} onChange={e => setLevel(i, { level: +e.target.value })} /></Field>
              <Field label="Monate nach Fälligkeit"><input type="number" min="0" max="24" value={l.monthsAfterDue} onChange={e => setLevel(i, { monthsAfterDue: +e.target.value })} /></Field>
              <Field label="und Tage"><input type="number" min="0" max="365" value={l.daysAfterDue} onChange={e => setLevel(i, { daysAfterDue: +e.target.value })} /></Field>
              <Field label="Bezeichnung"><input value={l.label} onChange={e => setLevel(i, { label: e.target.value })} /></Field>
            </div>
            <Field label="Eigener Mailtext (leer = Standardtext Mahnung)">
              <textarea rows={4} value={l.text ?? ''} onChange={e => setLevel(i, { text: e.target.value || null })} />
            </Field>
            <button className="link" onClick={() => set({ dunningLevels: s.dunningLevels.filter((_, j) => j !== i) })}>Entfernen</button>
          </fieldset>
        ))}
      </Card>

      <StatuteSettingsCard value={s.statutes} fixedQuorum={s.fixedQuorum} onChange={statutes => set({ statutes })} />

      <Card title="Online-Antrag">
        <label className="check">
          <input type="checkbox" checked={s.application.onlineOpen} disabled={cannotOpen} aria-describedby="opening-checks" onChange={e => setApp({ onlineOpen: e.target.checked })} />
          Online-Antrag offen
        </label>
        {checks.length > 0 && <div id="opening-checks">
          <p>{checks.every(c => c.done) ? 'Alles Nötige ist vorbereitet:' : s.application.onlineOpen ? 'Der Online-Antrag ist offen, aber es fehlt noch etwas:' : cannotOpen ? 'Öffnen geht erst, wenn alle Punkte mit „nötig“ erledigt sind:' : 'Das fehlt noch. Öffnen ist trotzdem möglich:'}</p>
          {checks.map(c => <div key={c.key} className="choice">
            <div><Badge tone={c.done ? 'ok' : c.blocks ? 'bad' : 'warn'}>{c.done ? 'erledigt' : c.blocks ? 'nötig' : 'empfohlen'}</Badge> {c.text}</div>
            {!c.done && c.link && <Link className="tap" to={c.link}>Öffnen</Link>}
            {!c.done && c.key === 'framework' && <span className="muted">Feld gleich hier darunter</span>}
            {!c.done && c.key === 'test-mail' && <a className="tap" href="#postausgang">Zum Postausgang</a>}
          </div>)}
        </div>}
        <p className="muted">Solange das nicht angehakt ist, zeigt das Online-Formular nur einen Hinweis, und der Server nimmt keine neuen Online-Anträge an. Bereits gestellte Anträge, ihre Bestätigung und Papieranträge funktionieren immer. Den Link zum Online-Formular setzt die Website des Vereins; die App selbst bietet ihn nicht an.</p>
        <Field label="Rahmenbeschluss, der die Aufnahme delegiert (Aktenzeichen, z. B. P-2026-001)">
          <input value={s.application.frameworkResolution ?? ''} onChange={e => setApp({ frameworkResolution: e.target.value || null })} />
        </Field>
        <p className="muted">Das Aktenzeichen wird bei jeder Entscheidung mitgespeichert. Ob der Beschluss vorliegt, prüft die App nicht.</p>
        <div className="grid2">
          <Field label="Link zu den Statuten"><input type="url" placeholder="https://" value={s.application.statutesUrl ?? ''} onChange={e => setApp({ statutesUrl: e.target.value || null })} /></Field>
          <Field label="Link zur Datenschutzinformation"><input type="url" placeholder="https://" value={s.application.privacyUrl ?? ''} onChange={e => setApp({ privacyUrl: e.target.value || null })} /></Field>
        </div>
        <p className="muted">Der Link zur Datenschutzinformation gilt nur, solange unter „Datenschutz“ keine Version veröffentlicht ist.</p>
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
        {msg && s.warnings?.map(w => <p key={w} className="warning">{w}</p>)}
        <div className="row">
          <button disabled={busy || !ibanOk || textsChanged || consentChanged || (s.course != null && !s.course.name.trim())} onClick={save}>Speichern</button>
          <button className="secondary" disabled={busy} onClick={() => { setS(null); setMsg(null) }}>Verwerfen</button>
        </div>
      </Card>

      <Card title="Erscheinungsbild">
        <p className="muted">
          Logo, Farben, Name und Links legt die Person fest, die die App für euch betreut.
          Hier wird angezeigt, was gerade verwendet wird; geändert wird es dort.
        </p>
        <dl className="facts">
          <dt>Anzeigename</dt><dd>{web.clubName || '–'}</dd>
          <dt>Logo der Web-App</dt><dd>{web.logo ? <img className="logo" src={web.logo} alt="" /> : '–'}</dd>
          <dt>Wappen der Web-App</dt><dd>{web.emblem ? <img className="logo" src={web.emblem} alt="" style={{ width: 'auto' }} /> : '–'}</dd>
          <dt>Hauptfarbe der Web-App</dt><dd>{web.brand ? <><span className="swatch" style={{ background: web.brand }} /> {web.brand}</> : '–'}</dd>
          {b && <>
            <dt>Logo in PDFs und Mails</dt>
            <dd>{b.logoFile ? <>{b.logoFile.split('/').pop()}{b.logoWidth && b.logoHeight ? `, ${b.logoWidth} × ${b.logoHeight} Pixel` : ''} ({sourceTexts[b.logoSource]})</> : sourceTexts.none}</dd>
            <dt>Wappen in PDFs und Mails</dt>
            <dd>{b.emblem.file ? <>{b.emblem.file.split('/').pop()}{b.emblem.width && b.emblem.height ? `, ${b.emblem.width} × ${b.emblem.height} Pixel` : ''} ({sourceTexts[b.emblem.source]})</> : sourceTexts.none}</dd>
            <dt>Hauptfarbe in PDFs und Mails</dt>
            <dd>{b.primaryColor ? <><span className="swatch" style={{ background: b.primaryColor }} /> {b.primaryColor} ({sourceTexts[b.colorSource]})</> : 'Dunkelgrau (keine Farbe eingerichtet)'}</dd>
            <dt>Impressum</dt><dd>{b.imprintUrl ?? '–'}</dd>
            <dt>Datenschutz</dt><dd>{b.privacyUrl ?? '–'}</dd>
          </>}
        </dl>
        {b && b.logo !== 'Ok' && b.logo !== 'None' && <p className="error" role="alert">{logoTexts[b.logo]}</p>}
        {b && b.emblem.state !== 'Ok' && b.emblem.state !== 'None' && <p className="error" role="alert">{emblemTexts[b.emblem.state]}</p>}
        {b && b.logoMailTooLarge && <p className="error" role="alert">Das Logo ist für Mails zu groß (über 200 KB); Mails zeigen dann nur den Vereinsnamen.</p>}
        {b && b.emblem.mailTooLarge && <p className="error" role="alert">Das Wappen ist für Mails zu groß (über 200 KB); Mails zeigen es dann nicht.</p>}
        {b && b.logo === 'None' && <p className="muted">{logoTexts.None} PDFs und Mails zeigen nur den Vereinsnamen.</p>}
        {b && b.problems.some(missingImprint) && <p className="error" role="alert">Impressum fehlt. Die Web-App, Mails und PDFs brauchen einen Link zum Impressum des Vereins. Der Betreiber trägt ihn in der Datei config.json unter „imprintUrl“ ein.</p>}
        {b && b.problems.some(p => !missingImprint(p)) && b.logo === 'None' && b.emblem.state === 'None' && <p className="error" role="alert">Die Dateien für Logo und Farben haben Fehler; Einzelheiten stehen im Protokoll des Servers.</p>}
        {logoProblem && <p className="error" role="alert">{logoProblem}</p>}
        {emblemProblem && <p className="error" role="alert">{emblemProblem}</p>}
        <p className="muted">Logo (links vom Namen) und Wappen (rechts, hoch und schmal, etwa 3:5) als PNG oder JPEG, am besten 1024 Pixel groß. WEBP und SVG zeigt die Web-App, PDFs aber nicht.</p>
      </Card>

      <MailOutbox />
    </>
  )
}
