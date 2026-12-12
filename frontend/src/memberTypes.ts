/** German labels of the member types (UC-M-11); the only place in the web app that names them. */
export const memberTypes = ['Supporting', 'Ordinary', 'Honorary'] as const
export type MemberType = typeof memberTypes[number]
/** Rules per type from the settings. */
export type MemberTypeInfo = { type: MemberType; label: string; pluralLabel: string; decidedBy: string; canVote: boolean; paysFee: boolean }

const labels: Record<string, [one: string, many: string, short: string]> = {
  Supporting: ['Fördermitglied', 'Fördermitglieder', 'Förder'],
  Ordinary: ['ordentliches Mitglied', 'ordentliche Mitglieder', 'ordentlich'],
  Honorary: ['Ehrenmitglied', 'Ehrenmitglieder', 'Ehren'],
}

export const typeLabel = (t: string) => labels[t]?.[0] ?? t
export const typePlural = (t: string) => labels[t]?.[1] ?? t
/** For tables and lists, e.g. "ordentlich". */
export const typeShort = (t: string) => labels[t]?.[2] ?? t

export const decidedByText = (b: string) => (b === 'GeneralAssembly' ? 'Beschluss der Generalversammlung' : 'Präsidiumsbeschluss')
