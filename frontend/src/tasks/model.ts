export type TaskStatus = 'Open' | 'Done' | 'Dropped'

export type Task = {
  id: string; title: string; note: string | null; dueOn: string; status: TaskStatus; overdue: boolean; reassign: string | null; mine: boolean
  responsibleId: string | null; responsible: string | null; assignedOn: string
  resolutionId: string | null; resolution: string | null; resolutionTitle: string | null
  meetingId: string | null; meetingStartsAt: string | null; agendaItem: string | null
  createdOn: string; closedOn: string | null; closedBy: string | null; closingText: string | null; deletedFrom: string | null; revision: number
}

export type MyTask = Pick<Task, 'id' | 'title' | 'note' | 'dueOn' | 'status' | 'overdue' | 'resolution' | 'agendaItem' | 'closedOn' | 'closingText' | 'revision'>

export type People = { people: { id: string; name: string; function: string | null }[]; withoutLogin: string[] }

export type Question = { resolutionId: string; label: string; title: string; date: string; meetingId: string | null }

export type AgendaSuggestion = { taskId: string; text: string; overdue: boolean }

export const statusText = (s: TaskStatus) => ({ Open: 'offen', Done: 'erledigt', Dropped: 'entfallen' })[s]
