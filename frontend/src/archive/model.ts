export const base = '/api/archive'

export type Ref = { id: string; label: string }
export type Batch = { id: string; name: string; createdAt: string; createdBy: string; scans: number; waiting: number; failed: number; questions: number; toConfirm: number; filed: number; waitingTooLong: number }
export type Overview = { batches: Batch[]; questions: number; due: number; removalsOpen: number; openReminderDays: number; renderProblem: string | null; limits: { maxFileBytes: number; maxPagesPerScan: number; maxScansPerBatch: number; maxPagesPerBatch: number; textRecognition: boolean } }
export type Scan = { id: string; batchId: string; fileName: string; contentType: string; size: number; pageCount: number; status: string; failure: string | null; failureText: string | null; attempts: number; uploadedAt: string; uploadedBy: string; sha256: string; notCuttable: string | null; canReread: boolean }
export type Doc = {
  id: string; scanId: string; batchId: string; scanName: string; firstPage: number; lastPage: number; status: string
  suggestedType: string; suggestedDate: string | null; suggestedTitle: string | null; reasons: string[]; suggestedPersons: Ref[]; unclear: string | null; unclearText: string | null
  type: string | null; date: string | null; title: string | null; persons: Ref[]; filedAt: string | null; filedBy: string | null; retainUntil: string | null; retentionDue: boolean
  resolutionId: string | null; resolutionLabel: string | null; receiptId: string | null; scanSha256: string; otherDocuments: number; removalPending: boolean
}

export const types = ['Resolution', 'Minutes', 'Receipt', 'Application', 'Contract', 'Letter', 'Other'] as const
export const typeText: Record<string, string> = {
  Resolution: 'Beschluss', Minutes: 'Protokoll', Receipt: 'Beleg', Application: 'Antrag', Contract: 'Vertrag', Letter: 'Schreiben', Other: 'Sonstiges',
}
export const scanStatusText: Record<string, string> = { Queued: 'wartet', Processing: 'wird gelesen', Done: 'gelesen', Failed: 'nicht lesbar' }
export const pages = (d: { firstPage: number; lastPage: number }) => (d.firstPage === d.lastPage ? `Seite ${d.firstPage}` : `Seiten ${d.firstPage}–${d.lastPage}`)
