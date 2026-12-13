export type Person = { id: string; name: string; active: boolean }

export type Entry = {
  id: string; kind: string; kindLabel: string; name: string; holders: Person[]; deputy: Person | null; keptAt: string; important: boolean
  singleHolder: boolean; holderGone: boolean; warning: string | null; updatedAt: string; updatedBy: string
}

export type Item = {
  id: string; kind: 'Entry' | 'Loan' | 'Task' | 'Role' | 'Standard' | 'Manual'; title: string; hint: string | null; successor: Person | null
  state: 'Done' | 'Noted' | 'Open'; doneOn: string | null; doneBy: string | null; note: string | null; derived: boolean; canTick: boolean
}

export type Checklist = {
  id: string; memberId: string | null; name: string; reason: string; function: string | null; endsOn: string | null; endPassed: boolean
  startedOn: string; startedBy: string; status: 'Open' | 'Closed'; closedOn: string | null; closedByName: string | null
  done: number; noted: number; open: number; items: Item[]
}

export type Suggestion = { memberId: string; name: string; officeTermId: string | null; reason: string; function: string | null; endsOn: string | null; why: string[]; items: Item[] }

export type HandoverSettings = { retentionMonths: number; reminderDays: number; suggestMonths: number; standardItems: { text: string; function: string | null }[] }

export const kinds: Record<string, string> = {
  BankAuthority: 'Zeichnungsberechtigung bei der Bank', Account: 'Konto oder Dienst', Domain: 'Domain', Key: 'Schlüssel', Device: 'Gerät',
  Document: 'Dokumente', SocialMedia: 'Social Media', ChatGroup: 'Chatgruppe', Other: 'Sonstiges',
}

export const reasons: Record<string, string> = {
  FunctionEnded: 'Funktion beendet', ResignationDeclared: 'Rücktritt erklärt', MemberLeft: 'Austritt aus dem Verein', Manual: 'Übergabe auf Wunsch',
}

export type MemberRow = { id: string; number: number | null; firstName: string; lastName: string; status: string }
