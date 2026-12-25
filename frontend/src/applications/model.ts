import { publicRequest } from '../api'
import { useLoad } from '../ui'
import type { MemberType } from '../memberTypes'
export type FormCategory = { key: string; label: string; amount: number; maxAge: number | null; requiresProof: boolean }
/** Advertising is given in the own area, never with an application. */
export type DeclarationKind = 'Statutes' | 'Privacy' | 'Photo' | 'Advertising'
export type FormDeclarationKind = Exclude<DeclarationKind, 'Advertising'>
export type FormDeclaration = { kind: FormDeclarationKind; text: string; required: boolean; url: string | null }
export type ApplicationForm = {
  feeCategories: FormCategory[]
  declarations: FormDeclaration[]
  textVersion: string
  course: { name: string; fee: number; startsOn: string | null } | null
  confirmationDays: number
  /** Published version of the privacy information the form refers to. */
  privacyInformation: number | null
  /** The club has opened the online application; closed: only paper applications and confirmations work. */
  open: boolean
}

export type Person = { firstName: string; lastName: string; birthDate: string; email: string; phone: string; callSign: string }
export type Proof = { fileName: string; contentBase64: string }
/** Persons carry a key so React keeps the right inputs when one is removed. */
export type Draft = {
  firstName: string; lastName: string; email: string; phone: string; callSign: string; birthDate: string
  street: string; postalCode: string; city: string
  feeCategory: string; proof: Proof | null; household: (Person & { key: number })[]; course: boolean
  guardianName: string; guardianEmail: string
  accepted: Record<FormDeclarationKind, boolean>
}

export const emptyDraft: Draft = {
  firstName: '', lastName: '', email: '', phone: '', callSign: '', birthDate: '', street: '', postalCode: '', city: '',
  feeCategory: '', proof: null, household: [], course: false, guardianName: '', guardianEmail: '',
  accepted: { Statutes: false, Privacy: false, Photo: false },
}

export const emptyPerson = (key: number) => ({ key, firstName: '', lastName: '', birthDate: '', email: '', phone: '', callSign: '' })

/** Only this category takes further persons (UC-M-08). */
export const FAMILY = 'family'

/** Completed years today; null without a complete date. */
export function ageOf(birthDate: string): number | null {
  const m = /^(\d{4})-(\d\d)-(\d\d)$/.exec(birthDate)
  if (!m) return null
  const now = new Date()
  const hadBirthday = now.getMonth() + 1 > +m[2] || (now.getMonth() + 1 === +m[2] && now.getDate() >= +m[3])
  return now.getFullYear() - +m[1] - (hadBirthday ? 0 : 1)
}

export const isMinor = (birthDate: string) => (ageOf(birthDate) ?? 18) < 18

const orNull = (s: string) => s.trim() || null

/** The request body; parts that the chosen options hide are not sent. */
export function toRequest(d: Draft, form: ApplicationForm) {
  const category = form.feeCategories.find(c => c.key === d.feeCategory)
  const minor = isMinor(d.birthDate)
  return {
    firstName: d.firstName.trim(), lastName: d.lastName.trim(), email: d.email.trim(), phone: d.phone.trim(), callSign: orNull(d.callSign),
    birthDate: d.birthDate, street: d.street.trim(), postalCode: d.postalCode.trim(), city: d.city.trim(),
    feeCategory: d.feeCategory,
    proof: category?.requiresProof ? d.proof : null,
    household: d.feeCategory !== FAMILY ? [] : d.household.map(p => ({
      firstName: p.firstName.trim(), lastName: p.lastName.trim(), birthDate: p.birthDate,
      email: orNull(p.email), phone: orNull(p.phone), callSign: orNull(p.callSign),
    })),
    course: form.course != null && d.course,
    guardianName: minor ? orNull(d.guardianName) : null,
    guardianEmail: minor ? orNull(d.guardianEmail) : null,
    statutesAccepted: d.accepted.Statutes, privacyAccepted: d.accepted.Privacy, photoConsent: d.accepted.Photo,
    textVersion: form.textVersion,
    privacyInformation: form.privacyInformation,
  }
}

export type ApplicationStatus = 'Unconfirmed' | 'Applied' | 'Accepted' | 'Completed' | 'Rejected' | 'Lapsed'
export type ListItem = {
  id: string; status: ApplicationStatus; name: string; callSign: string | null; feeCategory: string; courseName: string | null
  submittedAt: string; decidedAt: string | null; total: number | null; suggestedPayments: number
}
export type Detail = {
  id: string; status: ApplicationStatus; firstName: string; lastName: string; email: string; phone: string; callSign: string | null
  birthDate: string; age: number; street: string; postalCode: string; city: string; feeCategory: string
  paper: boolean; submittedAt: string; confirmedAt: string | null
  guardianName: string | null; guardianEmail: string | null; guardianConfirmedAt: string | null
  decidedAt: string | null; decidedBy: string | null; frameworkResolution: string | null; internalNote: string | null
  memberType: MemberType; exemptionProofUntil: string | null
  reference: string | null; feeYear: number | null; membershipFee: number; membershipFeePaidOn: string | null; paymentMailSentAt: string | null
  courseName: string | null; courseFee: number; courseFeeReason: string | null; courseFeePaidOn: string | null
  /** People of the household whose address already belongs to somebody else. */
  householdHints: string[]
  household: (Omit<Person, 'email' | 'phone' | 'callSign'> & { id?: string; email: string | null; phone: string | null; callSign: string | null })[]
  declarations: { kind: DeclarationKind; text: string; textVersion: string; givenAt: string }[]
  hasProof: boolean; requiresProof: boolean
}

export const statusText: Record<ApplicationStatus, [string, 'ok' | 'warn' | 'bad' | 'neutral']> = {
  Unconfirmed: ['unbestätigt', 'neutral'],
  Applied: ['zu entscheiden', 'warn'],
  Accepted: ['Zahlung offen', 'warn'],
  Completed: ['Mitglied', 'ok'],
  Rejected: ['abgelehnt', 'bad'],
  Lapsed: ['verfallen', 'neutral'],
}

export const declarationText: Record<DeclarationKind, string> = { Statutes: 'Statuten', Privacy: 'Datenschutz', Photo: 'Fotos', Advertising: 'Werbung per E-Mail' }

/** What is still to be paid; the parts are confirmed separately (UC-M-09). */
export const openFees = (a: Detail) => ({
  membership: a.status === 'Accepted' ? a.membershipFee : 0,
  course: (a.status === 'Accepted' || a.status === 'Completed') && a.courseName && !a.courseFeePaidOn ? a.courseFee : 0,
})

/** "30,50" or "30.50" as a number; empty counts as 0, anything else that is no amount as NaN. */
export const parseAmount = (s: string) => {
  const t = s.trim().replace(',', '.')
  return t === '' ? 0 : /^\d+(\.\d{1,2})?$/.test(t) ? +t : NaN
}
export const toCents = (n: number) => Math.round(n * 100)
export const formatAmount = (n: number) => n.toFixed(2).replace('.', ',')

/** Whether the club has opened the online application; undefined while unknown, so nothing is offered by mistake. */
export const useFormOpen = () => {
  const [form] = useLoad(() => publicRequest<ApplicationForm>('GET', '/api/applications/form'))
  return form?.open
}
