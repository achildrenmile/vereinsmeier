export type OfficeFunction = { name: string; seats: number; role: string | null }
export type OfficeSettings = { functions: OfficeFunction[]; termYears: number; reminderDays: number; assemblyYears: number; resignationNeedsSuccessor: boolean; registerNumber: string | null }

export type OfficeTerm = {
  id: string; memberId: string; name: string; function: string; appointment: 'Elected' | 'Coopted'; appointedOn: string
  resolutionLabel: string | null; recordedLater: boolean; startsOn: string; plannedEnd: string
  confirmationOpen: boolean; confirmedOn: string | null; confirmationLabel: string | null; resignationReceivedOn: string | null
  endedOn: string | null; endReason: EndReason | null; endLabel: string | null; endNote: string | null
  state: 'Future' | 'Current' | 'Expired' | 'Resigned' | 'Ended'; endWarning: string | null
  role: string | null; roleSuggestion: 'grant' | 'withdraw' | null
  roleGrantedAt: string | null; roleGrantedBy: string | null; roleWithdrawnAt: string | null; roleWithdrawnBy: string | null
  hints: string[]; canReport: 'Representative' | 'Departure' | null; canDelete: boolean
}
export type EndReason = 'EndOfTerm' | 'Resignation' | 'Removal' | 'Death'

export type OfficeOverview = {
  minimum: number; persons: number; termYears: number; resignationNeedsSuccessor: boolean; functions: OfficeFunction[]
  warnings: string[]; assembly: { last: string | null; due: string | null; planned: string | null }
  unrecorded: { memberId: string; name: string; function: string }[]; terms: OfficeTerm[]
}

export type Report = {
  id: string; kind: 'Representative' | 'ServiceAddress' | 'Statutes' | 'Departure'; status: 'Open' | 'Done' | 'NotNeeded'; title: string
  function: string | null; personName: string | null; eventOn: string; effectiveOn: string | null; dueOn: string | null; overdue: boolean; voluntary: boolean
  birthPlace: string | null; birthDate: string | null; address: string | null; memberBirthDate: string | null; memberAddress: string | null
  missing: string[]; hints: string[]; canReopen: boolean; reportedOn: string | null; channel: string | null; confirmation: string | null
  noReportReason: string | null; statutesUsableFrom: string | null; createdAt: string; createdBy: string; closedAt: string | null; closedBy: string | null
}
export type ReportOverview = {
  reports: Report[]; serviceAddress: { address: string; validFrom: string | null; updatedAt: string; updatedBy: string } | null
  registerNumberMissing: boolean; statutesCandidates: { resolutionId: string; label: string }[]
}

export type Resolution = { id: string; label: string; title: string; date: string; outcome: string; body: string }

export const endReasons: Record<EndReason, string> = { EndOfTerm: 'Ende der Funktionsperiode', Resignation: 'Rücktritt', Removal: 'Enthebung', Death: 'Tod' }
export const channels: Record<string, string> = { Online: 'online', Email: 'E-Mail', Post: 'Post', InPerson: 'persönlich' }
