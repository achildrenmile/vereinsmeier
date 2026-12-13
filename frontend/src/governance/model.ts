/** Types and helpers shared by the governance components. */
export type NamedRef = { id: string; label: string }
export type PraesidiumMember = { id: string; name: string; function: string | null }
export type ResolutionDetail = {
  id: string; label: string; body: string; date: string; title: string; text: string; yes: number; no: number; abstain: number
  outcome: string; castingVoteUsed: boolean; requiresAllPraesidium: boolean; meetingId: string | null; circularId: string | null
  conflicted: NamedRef[]; members: NamedRef[]; cashEntries: NamedRef[]
  historic: boolean; originalNumber: string | null; enteredAt: string | null; enteredBy: string | null; scanId: string | null
}
export type CashEntry = { id: string; date: string; amount: number; text: string; counterparty: string | null }

export const outcomeText = (o: string) => (o === 'Adopted' ? 'angenommen' : 'abgelehnt')
export const bodyLabel = (b: string) => (b === 'GeneralAssembly' ? 'GV' : 'Präsidium')
