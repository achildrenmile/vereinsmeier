import { useState } from 'react'
import { api, date } from '../api'
import { getConfig, logoUrl } from '../config'
import { Card, ErrorBox, Field, useAction, useLoad } from '../ui'
import MailOutbox from './MailOutbox'

type FeeCategory = { key: string; label: string; amount: number; maxAge: number | null; requiresProof: boolean; fallbackKey: string }
type DunningLevel = { level: number; daysAfterDue: number; label: string; text: string | null }
type Templates = {
  feeNoticeSubject: string; feeNoticeBody: string
  dunningSubject: string; dunningBody: string
  loanReminderSubject: string; loanReminderBody: string
}
type Settings = {
  name: string; iban: string; bic: string | null; approvalThreshold: number
  feeCategories: FeeCategory[]; dunningLevels: DunningLevel[]; mailTemplates: Templates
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
]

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
  const ibanOk = ibanValid(s.iban)
  const branding = getConfig()
  const logo = logoUrl()

  const save = () => run(async () => {
    const { overridden: _o, updatedAt: _u, updatedBy: _b, placeholders: _p, ...input } = s
    const saved = await api.put<Settings>('/api/settings', input)
    setS(saved)
    setMsg('Gespeichert. Die Änderungen gelten ab sofort für Vorschreibungen, Mahnungen und Kassa.')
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
          <button disabled={busy || !ibanOk} onClick={save}>Speichern</button>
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
