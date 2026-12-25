import { useState } from 'react'
import { api } from '../api'
import { Card, ErrorBox, Field, useAction, useLoad } from '../ui'
import CircularResolutions from '../governance/CircularResolutions'
import ResolutionRegister from '../governance/ResolutionRegister'
import { TaskQuestions } from '../tasks/Panels'
import { castingVoteProblem, type PraesidiumMember } from '../governance/model'
import { CastingVote, ConflictPicker, LinkPicker } from '../governance/shared'

const empty = { reason: '', title: '', text: '', yes: 0, no: 0, abstain: 0, chair: '', all: false, conflicted: [] as string[], members: [] as string[], cashEntries: [] as string[] }

export default function Resolutions() {
  const [version, setVersion] = useState(0)
  const reload = () => setVersion(v => v + 1)
  const [f, setF] = useState(empty)
  const [run, actionError, busy] = useAction(() => { setF(empty); reload() })
  const tie = f.yes === f.no && f.yes > 0 && !f.all
  const [praesidium] = useLoad(() => api.get<PraesidiumMember[]>('/api/praesidium'))
  const chairs = praesidium?.filter(p => p.chair).map(p => ({ id: p.id, label: p.name })) ?? null
  const castingVote = tie && !!chairs && castingVoteProblem(chairs, f.conflicted, null) === null

  return (
    <>
      <CircularResolutions onDecided={reload} />
      <Card title="Beschluss ohne Sitzung erfassen">
        <p className="muted">Nur für das Präsidium und nur als Ausnahme: Beschlüsse in Sitzungen bitte unter „Sitzungen“ erfassen (mit Anwesenheit), schriftliche Beschlüsse als Umlaufbeschluss. Beschlüsse der Generalversammlung gibt es nur in einer Sitzung. Der Eintrag wird im Register als „ohne Sitzung erfasst“ gekennzeichnet. Das Datum ist immer heute.</p>
        <Field label="Warum gab es keine Sitzung?"><textarea rows={2} maxLength={1000} value={f.reason} onChange={e => setF({ ...f, reason: e.target.value })} /></Field>
        <Field label="Titel"><input value={f.title} onChange={e => setF({ ...f, title: e.target.value })} /></Field>
        <Field label="Text"><textarea value={f.text} onChange={e => setF({ ...f, text: e.target.value })} /></Field>
        <div className="grid3">
          <Field label="Ja"><input type="number" min={0} value={f.yes} onChange={e => setF({ ...f, yes: +e.target.value })} /></Field>
          <Field label="Nein"><input type="number" min={0} value={f.no} onChange={e => setF({ ...f, no: +e.target.value })} /></Field>
          <Field label="Enthaltung"><input type="number" min={0} value={f.abstain} onChange={e => setF({ ...f, abstain: +e.target.value })} /></Field>
        </div>
        {tie && <CastingVote chairs={chairs} present={null} conflicted={f.conflicted} value={f.chair} onChange={chair => setF({ ...f, chair })} />}
        <label className="check"><input type="checkbox" checked={f.all} onChange={e => setF({ ...f, all: e.target.checked })} />
          Geschäft mit einem Präsidiumsmitglied (Statuten § 15.3: Zustimmung aller nicht befangenen Mitglieder nötig)</label>
        <ConflictPicker value={f.conflicted} onChange={ids => setF({ ...f, conflicted: ids })} />
        <LinkPicker members={f.members} cashEntries={f.cashEntries} onChange={(members, cashEntries) => setF({ ...f, members, cashEntries })} />
        <ErrorBox error={actionError} />
        <button disabled={busy || !f.title || !f.reason.trim()} onClick={() => run(() => api.post('/api/resolutions', {
          body: 'Praesidium', reason: f.reason, title: f.title, text: f.text, yes: f.yes, no: f.no, abstain: f.abstain,
          chairVotedYes: castingVote && f.chair ? f.chair === 'yes' : null,
          requiresAllPraesidium: f.all, conflictedMemberIds: f.conflicted, memberIds: f.members, cashEntryIds: f.cashEntries,
        }))}>Beschluss speichern</button>
      </Card>
      <TaskQuestions version={version} onAnswered={reload} />
      <ResolutionRegister version={version} />
    </>
  )
}
