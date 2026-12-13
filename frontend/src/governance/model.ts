/** Types and helpers shared by the governance components. */
export type NamedRef = { id: string; label: string }
export type PraesidiumMember = { id: string; name: string; function: string | null }
export type ResolutionDetail = {
  id: string; label: string; body: string; date: string; title: string; text: string; yes: number; no: number; abstain: number
  outcome: string; castingVoteUsed: boolean; requiresAllPraesidium: boolean; meetingId: string | null; circularId: string | null
  conflicted: NamedRef[]; members: NamedRef[]; cashEntries: NamedRef[]; withoutMeetingReason: string | null
  /** Kind and majority of a resolution on the statutes or the dissolution. */
  requirement: string | null
  kind: string
  /** Fewer than the required share were present, only because members with a conflict were absent. */
  quorumNote: string | null
  /** Why a membership ended by this resolution. */
  endingReasons: { memberId: string; member: string; text: string }[]
  historic: boolean; originalNumber: string | null; enteredAt: string | null; enteredBy: string | null; scanId: string | null
}
export type CashEntry = { id: string; date: string; amount: number; text: string; counterparty: string | null }

export type Majorities = { unanimousExpulsion: boolean; qualified: string; expulsionGround: string; arrearsMonths: number }

/** Kinds whose member is fixed since the meeting. */
export const isEnding = (kind: string) => kind === 'ArrearsEnding' || kind === 'Expulsion'

export const outcomeText = (o: string) => (o === 'Adopted' ? 'angenommen' : 'abgelehnt')
export const bodyLabel = (b: string) => (b === 'GeneralAssembly' ? 'GV' : 'Präsidium')
