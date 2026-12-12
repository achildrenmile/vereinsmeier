import type { MemberTypeInfo } from '../memberTypes'

export type Kind = 'Information' | 'Advertising'
export type Audience = 'AllActive' | 'MemberTypes' | 'Course' | 'Functions' | 'SinglePersons'
export type Delivery = { waiting: number; sent: number; failed: number; unclear: number; stopped: number }
export type Attachment = { id: string; name: string; contentType: string; size: number }
export type Draft = {
  kind: Kind; subject: string; body: string; audience: Audience; memberTypes: string[]; courseName: string | null
  functions: string[]; addedMemberIds: string[]; removedMemberIds: string[]
}
export type CircularMail = Draft & {
  id: string; status: 'Draft' | 'Sent'; updatedAt: string; updatedBy: string; sentAt: string | null; sentBy: string | null; replyTo: string | null
  recipientCount: number; personCount: number; leftOutCount: number; resentAt: string | null; resentBy: string | null
  confirmedNoAdvertising: boolean; stoppedAt: string | null; stoppedBy: string | null; stoppedCount: number; recipientsDeletedAt: string | null
  attachments: Attachment[]; delivery: Delivery | null
}
export type ListItem = {
  id: string; status: 'Draft' | 'Sent'; kind: Kind; subject: string; updatedAt: string; updatedBy: string; sentAt: string | null; sentBy: string | null
  recipientCount: number; delivery: Delivery | null
}
export type Options = {
  memberTypes: MemberTypeInfo[]; courses: string[]; functions: string[]; bodyPlaceholders: string[]; subjectPlaceholders: string[]
  maxAttachmentBytes: number; perHour: number; replyTo: string | null; ownAddress: string | null
}
export type Preview = {
  count: number; persons: number; leftOut: number; recipients: { address: string; names: string[] }[]; unreachable: { name: string; reason: string }[]
  subject: string; text: string; html: string; from: string; replyTo: string | null; perHour: number; hours: number; problems: string[]; hash: string
}
export type RecipientState = 'Waiting' | 'Sent' | 'Failed' | 'Unclear' | 'Stopped'
export type Recipient = { id: string; address: string; names: string[]; state: RecipientState; detail: string | null; sentAt: string | null }

export const url = '/api/circular-mails'
export const page = '/rundschreiben'
export const kindText: Record<Kind, string> = { Information: 'Vereinsinformation', Advertising: 'Werbung' }
export const stateText: Record<RecipientState, [string, 'ok' | 'warn' | 'bad' | 'neutral']> = {
  Waiting: ['wartet', 'neutral'], Sent: ['verschickt', 'ok'], Failed: ['fehlgeschlagen', 'bad'], Unclear: ['unklar', 'warn'], Stopped: ['nicht verschickt', 'neutral'],
}
export const emptyDraft: Draft = {
  kind: 'Information', subject: '', body: 'Hallo {vorname},\n\n', audience: 'AllActive', memberTypes: [], courseName: null, functions: [], addedMemberIds: [], removedMemberIds: [],
}
export const draftOf = (c: CircularMail): Draft => ({
  kind: c.kind, subject: c.subject, body: c.body, audience: c.audience, memberTypes: c.memberTypes, courseName: c.courseName, functions: c.functions,
  addedMemberIds: c.addedMemberIds, removedMemberIds: c.removedMemberIds,
})
export const mails = (n: number) => (n === 1 ? '1 E-Mail' : `${n} E-Mails`)
export const persons = (n: number) => (n === 1 ? '1 Person' : `${n} Personen`)
export const when = (d: string | null) => (d ? new Date(d).toLocaleString('de-AT', { dateStyle: 'short', timeStyle: 'short' }) : '')
export const size = (bytes: number) => (bytes < 1024 * 1024 ? `${Math.max(1, Math.round(bytes / 1024))} KB` : `${(bytes / 1024 / 1024).toLocaleString('de-AT', { maximumFractionDigits: 1 })} MB`)
