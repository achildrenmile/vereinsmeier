import { date } from '../api'
import type { MemberTypeInfo } from '../memberTypes'

export type Kind = 'MemberList' | 'WebsiteAccounts' | 'MailContacts' | 'ChatGroup' | 'BankStatement' | 'ApplicationForms' | 'Completion'
export type Status = 'Open' | 'Member' | 'NotMember' | 'Done'
export type Option = { key: string; label: string }

export type Source = { id: string; kind: Kind; name: string; rows: number; missing: number; createdAt: string; lastImportAt: string | null; lastImportBy: string | null }
export type Overview = {
  sources: Source[]; open: number; members: number; notMembers: number; done: number; strongSuggestions: number; weakSuggestions: number
  deletesAt: string | null; deletionSoon: boolean; retentionDays: number; fields: Option[]; memberTypes: MemberTypeInfo[]; feeCategories: Option[]; feeAmounts: number[]
}

export type FileOptions = { sheet: string | null; headerRow: number | null; delimiter: string | null; encoding: string | null }
export type Layout = { columns: Record<string, string> | null; keyColumn: string | null; file: FileOptions | null }
export type Counts = { rows: number; new: number; updated: number; unchanged: number; missing: number; done: number }
export type ImportPreview = {
  format: string; sheets: string[]; layout: Layout; columns: { name: string; samples: string[] }[]; hiddenColumns: string[]; forgotten: string[]
  counts: Counts; rows: { line: number; values: { field: string; value: string }[]; effect: 'New' | 'Updated' | 'Unchanged' | 'Done' }[]; notes: string[]
}

export type Person = {
  id: string; name: string; callSign: string | null; status: Status; sources: string[]; contradictions: number; missing: string[]; hasDuplicates: boolean
  goneFromSource: boolean; link: LinkState | null; memberNumber: number | null; hasApplication: boolean; lastPayment: string | null; hasNote: boolean
}
export type LinkState = 'Sent' | 'Expired' | 'Guardian' | 'ToReview' | 'Reviewed'

export type Value = { value: string; display: string; sources: string[]; fromMember: boolean; gone: boolean; isNew: boolean; chosen: boolean }
export type FieldState = {
  field: string; label: string; status: 'Missing' | 'Single' | 'Chosen' | 'Contradiction'; value: string | null; display: string | null
  leftEmpty: boolean; chosenBy: string | null; chosenAt: string | null; locked: boolean; values: Value[]
}
export type Reference = { id: string; name: string; detail: string }
export type PersonDetail = {
  id: string; name: string; status: Status; note: string | null; decidedBy: string | null; decidedAt: string | null; fields: FieldState[]
  evidence: { label: string; display: string; source: string }[]
  merged: { id: string; name: string; sources: string[]; mergedAt: string; note: string | null }[]
  link: { state: LinkState; email: string; sentAt: string; sentBy: string; expiresAt: string; completedAt: string | null; guardianName: string | null; declarations: string[] } | null
  member: Reference | null; application: Reference | null; memberType: string; exemptionProofUntil: string | null
  householdPersonId: string | null; householdMemberId: string | null; isHouseholdHead: boolean
}

export type Target = 'Row' | 'Member' | 'Application'
export type Side = { target: Target; id: string; name: string; sources: string[]; values: { label: string; value: string }[] }
export type Suggestion = { strength: 'Strong' | 'Weak'; reasons: string[]; family: boolean; left: Side; right: Side }
export type Duplicates = { suggestions: Suggestion[]; rejected: { personId: string; personName: string; target: Target; targetId: string; targetName: string }[] }

export type Item = {
  personId: string; name: string; action: 'Create' | 'Update'; memberNumber: number | null; memberType: string | null; entryDate: string; household: string | null
  changes: { label: string; from: string | null; to: string }[]; fee: string; problems: string[]; hints: string[]
}
export type Preview = { items: Item[]; notMembers: number; deletesEverything: boolean; stamp: string }

export const kindText: Record<Kind, string> = {
  MemberList: 'Mitgliederliste (Excel oder CSV)', WebsiteAccounts: 'Benutzerkonten der Website (CSV)', MailContacts: 'E-Mail-Kontakte (CSV)',
  ChatGroup: 'Chat-Gruppe (Liste der Anzeigenamen)', BankStatement: 'Kontoauszug', ApplicationForms: 'Beitrittsformulare (abgetippte Liste)', Completion: 'Angaben der Personen',
}
export const statusText: Record<Status, [string, 'ok' | 'warn' | 'neutral']> = {
  Open: ['offen', 'warn'], Member: ['Mitglied', 'ok'], NotMember: ['kein Mitglied', 'neutral'], Done: ['abgeschlossen', 'neutral'],
}
export const linkText: Record<LinkState, [string, 'ok' | 'warn' | 'neutral']> = {
  Sent: ['Link verschickt', 'neutral'], Expired: ['Link abgelaufen', 'warn'], Guardian: ['wartet auf erziehungsberechtigte Person', 'neutral'],
  ToReview: ['Angaben prüfen', 'warn'], Reviewed: ['Angaben geprüft', 'ok'],
}
export const dateTime = (d: string) => `${date(d)}, ${new Date(d).toLocaleTimeString('de-AT', { hour: '2-digit', minute: '2-digit' })}`
export const base = '/api/takeover'

export type JobStatus = 'Uploaded' | 'Released' | 'Sending' | 'Done' | 'Failed' | 'Refused' | 'Confirmed'
export const recognisedFields = ['FirstName', 'LastName', 'Email', 'Phone', 'CallSign', 'BirthDate', 'Street', 'PostalCode', 'City', 'EntryDate'] as const
export type RecognisedField = (typeof recognisedFields)[number]
export type RecognisedRow = Record<'firstName' | 'lastName' | 'email' | 'phone' | 'callSign' | 'birthDate' | 'street' | 'postalCode' | 'city' | 'entryDate', string>
export type ImageJob = {
  id: string; status: JobStatus; width: number; height: number; sizeBytes: number; sha256: string; uploadedAt: string; uploadedBy: string
  releasedAt: string | null; releasedBy: string | null; sentAt: string | null; model: string | null; failure: string; failureText: string | null
  result: { rows: RecognisedRow[]; illegible: boolean } | null
}
export type RecognitionStatus = {
  enabled: boolean; keyConfigured: boolean; provider: string; host: string; model: string; country: string; entryComplete: boolean; missing: string[]
  missingToSwitchOn: string[]; active: boolean; destination: string
  usage: { imagesToday: number; dailyImageLimit: number; costThisMonth: number; monthlyCostLimit: number }
}
export const jobText: Record<JobStatus, [string, 'ok' | 'warn' | 'neutral']> = {
  Uploaded: ['nicht gesendet', 'neutral'], Released: ['freigegeben, wartet', 'warn'], Sending: ['wird gelesen', 'warn'], Done: ['Vorschlag da', 'ok'],
  Failed: ['nicht gelesen', 'warn'], Refused: ['nicht gelesen', 'warn'], Confirmed: ['übernommen', 'ok'],
}
