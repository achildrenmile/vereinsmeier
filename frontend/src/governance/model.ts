/** Types and helpers shared by the governance components. */
export type NamedRef = { id: string; label: string }
export type PraesidiumMember = { id: string; name: string; function: string | null; chair: boolean }

/** Why the vote of the chair cannot decide a tie; null: it can. The server decides by the same rules (ADR 0006). */
export function castingVoteProblem(chairs: NamedRef[], conflicted: string[], present: string[] | null, chairFunction?: string): string | null {
  const office = chairFunction ? `die Funktion „${chairFunction}“` : 'die Funktion, deren Stimme entscheidet'
  if (chairs.length === 0) return `Niemand hat an diesem Tag ${office}.`
  if (chairs.length > 1) return `Mehrere Personen haben an diesem Tag ${office}: ${chairs.map(c => c.label).join(', ')}.`
  if (conflicted.includes(chairs[0].id)) return `${chairs[0].label} ist befangen.`
  if (present && !present.includes(chairs[0].id)) return `${chairs[0].label} ist nicht als anwesend gespeichert.`
  return null
}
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
  /** Day of entry, only if it is not the day of the decision. */
  enteredLaterOn: string | null
}
export type CashEntry = { id: string; date: string; amount: number; text: string; counterparty: string | null }

export type Majorities = { unanimousExpulsion: boolean; qualified: string; expulsionGround: string; arrearsMonths: number }

/** Kinds whose member is fixed since the meeting. */
export const isEnding = (kind: string) => kind === 'ArrearsEnding' || kind === 'Expulsion'

export const outcomeText = (o: string) => (o === 'Adopted' ? 'angenommen' : 'abgelehnt')
export const bodyLabel = (b: string) => (b === 'GeneralAssembly' ? 'GV' : 'Präsidium')
