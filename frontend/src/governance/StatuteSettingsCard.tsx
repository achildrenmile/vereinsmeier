import { Card, Field } from '../ui'

export type StatuteSettings = {
  quorumParts: number; quorumOfParts: number; arrearsMonths: number; arrearsReportDays: number; dunningHintDone: boolean
  arrearsClause: string | null; expulsionClause: string | null; expulsionGround: string | null; arbitrationText: string | null
}

/** Quorum, arrears and expulsion as the statutes have them (ADR 0006, UC-F-03, UC-M-05). */
export default function StatuteSettingsCard({ value: s, fixedQuorum, onChange }: { value: StatuteSettings; fixedQuorum: number | null; onChange: (s: StatuteSettings) => void }) {
  const set = (patch: Partial<StatuteSettings>) => onChange({ ...s, ...patch })
  return (
    <Card title="Statuten: Beschlussfähigkeit, Beitragsrückstand und Ausschluss">
      <div className="grid2">
        <Field label="Präsidium beschlussfähig: anwesend mindestens"><input type="number" min="1" value={s.quorumParts} onChange={e => set({ quorumParts: +e.target.value })} /></Field>
        <Field label="von je (z. B. 2 von 3 = zwei Drittel)"><input type="number" min="1" value={s.quorumOfParts} onChange={e => set({ quorumOfParts: +e.target.value })} /></Field>
      </div>
      <p className="muted">Gerechnet wird mit den Mitgliedern des Präsidiums am Tag der Sitzung, aufgerundet. Anwesende Befangene zählen mit, stimmen aber nicht mit ab. Außerdem müssen alle eingeladen sein.</p>
      {fixedQuorum != null && <p className="warning">In der Konfiguration des Betriebs steht noch die feste Zahl {fixedQuorum} (Club__PraesidiumQuorum). Sie wird nicht mehr verwendet, es gilt der Anteil oben.</p>}
      <div className="grid2">
        <Field label="Beendigung wegen Beitragsrückstand möglich nach (volle Monate)"><input type="number" min="1" max="24" value={s.arrearsMonths} onChange={e => set({ arrearsMonths: +e.target.value })} /></Field>
        <Field label="Meldung an das Präsidium (Tage nach der letzten Mahnung)"><input type="number" min="1" max="365" value={s.arrearsReportDays} onChange={e => set({ arrearsReportDays: +e.target.value })} /></Field>
        <Field label="Statutenstelle: Beendigung wegen Beitragsrückstand"><input maxLength={50} placeholder="z. B. § 9.4" value={s.arrearsClause ?? ''} onChange={e => set({ arrearsClause: e.target.value })} /></Field>
        <Field label="Statutenstelle: Ausschluss wegen des Verhaltens"><input maxLength={50} placeholder="z. B. § 9.3" value={s.expulsionClause ?? ''} onChange={e => set({ expulsionClause: e.target.value })} /></Field>
      </div>
      <p className="muted">Beide Stellen stehen im Schreiben an das Mitglied. Leer: Das Schreiben verweist ohne Nummer auf die Statuten. Eine andere Beendigung durch das Präsidium gehört nicht hierher.</p>
      <Field label="Wann ein Ausschluss möglich ist (steht über dem Feld für die Begründung)"><textarea rows={3} maxLength={1000} value={s.expulsionGround ?? ''} onChange={e => set({ expulsionGround: e.target.value })} /></Field>
      <Field label="Hinweis auf die Schlichtungseinrichtung (im Schreiben zum Ausschluss)"><textarea rows={3} maxLength={1000} value={s.arbitrationText ?? ''} onChange={e => set({ arbitrationText: e.target.value })} /></Field>
    </Card>
  )
}
