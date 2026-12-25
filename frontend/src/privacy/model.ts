export type Tone = 'ok' | 'warn' | 'bad' | 'neutral'

export type Activity = {
  id: string; templateKey: string | null; title: string; purpose: string; legalBasis: string; personCategories: string; dataCategories: string
  recipients: string; thirdCountries: string; periods: string; erasureNote: string; securityMeasures: string
  needsReview: boolean; missing: string[]; processors: string[]; updatedAt: string; updatedBy: string
}
export type RecordVersion = { number: number; approvedOn: string; approvedBy: string; resolutionLabel: string | null }
export type ProcessingRecord = {
  entries: Activity[]; missingTemplates: string[]; blockers: string[]; contentHash: string; changedSinceApproval: boolean; versions: RecordVersion[]
}

export type Processor = {
  id: string; name: string; kind: 'Processor' | 'Recipient'; serviceKey: string | null; purpose: string; dataCategories: string; place: string
  thirdCountry: boolean | null; safeguards: string; agreementDate: string | null; agreementUrl: string | null; hasAgreementFile: boolean
  activityIds: string[]; endedOn: string | null; releasedAt: string | null; releasedBy: string | null; missing: string[]; updatedAt: string
}
export type ProcessorTemplate = { name: string; purpose: string; dataCategories: string; place: string; thirdCountry: boolean; safeguards: string; recipient: string; retention: string; sources: string }
export type ServiceState = { key: string; name: string; allowed: boolean; missing: string[]; template: ProcessorTemplate | null }

export type RequestKind = 'Access' | 'Rectification' | 'Erasure' | 'Restriction' | 'Portability' | 'Objection' | 'ConsentWithdrawal'
export type Outcome = 'Fulfilled' | 'PartlyFulfilled' | 'Refused'
export type DataRequest = {
  id: string; kind: RequestKind; receivedOn: string; memberId: string | null; name: string; email: string | null; note: string | null
  firstDueOn: string; dueOn: string; dueOnNonWorkingDay: string | null; daysLeft: number; overdue: boolean; canExtend: boolean
  identityCheckedOn: string | null; identityCheckedBy: string | null; identityMethod: string | null
  extensionMonths: number; extendedOn: string | null; extensionReason: string | null; extensionNoticeOn: string | null
  erasedAt: string | null; erasedBy: string | null; answeredOn: string | null; answeredBy: string | null; outcome: Outcome | null; answer: string | null
  deletedFrom: string | null
}
export type Erasable = { id: string; name: string; text: string; blocker: string | null }
export type ErasurePreview = {
  member: Erasable | null; auditor: Erasable | null; takeover: Erasable | null; applications: Erasable[]; removed: string[]; stays: { what: string; reason: string; until: string | null }[]
  manual: string[]; others: string[]; unclear: string[]; answerText: string
}

export type Risk = 'NotAssessed' | 'Unlikely' | 'Likely' | 'High'
export type Breach = {
  id: string; number: number; title: string; description: string; knownAt: string; knownAtLocal: string; dueAt: string; dueAtText: string
  countdownRunning: boolean; overdue: boolean; occurredText: string; dataCategories: string; personCategories: string
  personCount: number | null; recordCount: number | null; consequences: string; measures: string
  risk: Risk; riskReason: string; assessedBy: string | null; assessedAt: string | null
  reportedAt: string | null; reportReference: string | null; lateReason: string | null; noReportReason: string | null
  personsInformedOn: string | null; personsNotInformedReason: string | null
  createdAt: string; createdBy: string; closedAt: string | null; closedBy: string | null; open: string[]
}
export type Change = { at: string; actor: string; action: string; changes: Record<string, unknown> }

export type Information = { number: number; text: string; publishedOn: string }
export type InformationItem = Information & { resolutionLabel: string | null; publishedBy: string; declarations: number }
export type ConsentText = { id: string; version: string; statutesText: string; privacyText: string; photoText: string; recordedAt: string; recordedBy: string }
export type PrivacySettings = { controllerDetails: string; contactName: string | null; contactEmail: string | null; contactPhone: string | null; requestRetentionMonths: number; reviewReminderMonths: number }
export type PhotoConsent = { memberId: string; state: 'None' | 'Given' | 'Withdrawn'; since: string }

export const kindText: Record<RequestKind, string> = {
  Access: 'Auskunft', Rectification: 'Berichtigung', Erasure: 'Löschung', Restriction: 'Einschränkung',
  Portability: 'Datenübertragung', Objection: 'Widerspruch', ConsentWithdrawal: 'Widerruf einer Einwilligung',
}
export const kindHint: Record<RequestKind, string> = {
  Access: 'Lade den Export herunter und schick ihn der Person auf einem sicheren Weg.',
  Rectification: 'Stell die Daten richtig und sag der Person, was du geändert hast. Name, Geburtsdatum, Rufzeichen, Adresse, Telefon und E-Mail änderst du beim Mitglied unter „Daten korrigieren“.',
  Erasure: 'Die Vorschau zeigt, was gelöscht werden kann und was bleiben muss.',
  Restriction: 'Die App sperrt die Daten nicht automatisch. Halte in der Antwort fest, welche Daten der Verein bis wann nicht verwendet.',
  Portability: 'Der Export ist maschinenlesbar (JSON).',
  Objection: 'Ein Widerspruch betrifft Verarbeitungen auf Basis eines berechtigten Interesses. Prüf, ob es zwingende Gründe gibt, und begründe die Entscheidung. Rundschreiben kannst du hier direkt abstellen; bei Werbung ist keine Abwägung möglich.',
  ConsentWithdrawal: 'Ein Widerruf gilt ab sofort. Die Einwilligungen eines Mitglieds zu Fotos und zu Werbung kannst du hier direkt widerrufen.',
}
export const outcomeText: Record<Outcome, string> = { Fulfilled: 'erfüllt', PartlyFulfilled: 'teilweise erfüllt', Refused: 'abgelehnt' }
export const riskText: Record<Risk, [string, Tone]> = {
  NotAssessed: ['nicht bewertet', 'warn'], Unlikely: ['voraussichtlich kein Risiko', 'ok'], Likely: ['Risiko', 'warn'], High: ['hohes Risiko', 'bad'],
}

export const dateTime = (t: string | null) => t
  ? new Date(t).toLocaleString('de-AT', { timeZone: 'Europe/Vienna', day: '2-digit', month: '2-digit', year: 'numeric', hour: '2-digit', minute: '2-digit' }) : ''

/** Now as the value of a datetime-local input, in Austrian time. */
export const nowLocal = () => new Date().toLocaleString('sv-SE', { timeZone: 'Europe/Vienna' }).slice(0, 16).replace(' ', 'T')

export type ReviewFact = { text: string; attention: boolean }
export type ReviewItem = {
  key: string; title: string; question: string; link: string | null; done: boolean; note: string | null; doneAt: string | null; doneBy: string | null; facts: ReviewFact[]
}
export type ReviewAssessment = { id: string; kind: 'DataProtectionOfficer' | 'ImpactAssessment' | 'NewProcessing'; label: string; subject: string | null; decision: 'Needed' | 'NotNeeded' | null; reason: string }
export type Review = {
  id: string; number: number; startedAt: string; startedBy: string; completed: boolean; completedOn: string | null; completedBy: string | null; validUntil: string | null
  items: ReviewItem[]; backupTestedOn: string | null; backupNote: string | null; assessments: ReviewAssessment[]
  suggestions: { subject: string; reason: string; assessed: boolean }[]; open: string[]; summary: string | null
}
export type ReviewListItem = { id: string; number: number; startedOn: string; completed: boolean; completedOn: string | null; completedBy: string | null; validUntil: string | null }
export type ReviewStatus = { state: 'Never' | 'Current' | 'Due'; lastCompletedOn: string | null; validUntil: string | null; draftId: string | null; message: string; security: SecurityCheck[] }
export type SecurityCheck = { kind: 'SecurityTest' | 'Hardening'; label: string; doneOn: string | null; validUntil: string | null; overdue: boolean; note: string | null; recordedAt: string | null; recordedBy: string | null; message: string }
