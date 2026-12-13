import { useState } from 'react'
import { api, date } from '../api'
import { Badge, Card, ErrorBox, Field, useAction, useLoad } from '../ui'
import { ConflictPicker, LinkPicker } from './shared'
import type { NamedRef } from './model'

type Vote = { memberId: string; member: string; choice: string; at: string; actor: string }
type Circular = {
  id: string; title: string; text: string; startedAt: string; startedBy: string; deadline: string; requiresAllPraesidium: boolean
  status: string; closedAt: string | null; failureReason: string | null; resolutionId: string | null; resolutionLabel: string | null
  eligible: NamedRef[]; conflicted: NamedRef[]; members: NamedRef[]; cashEntries: NamedRef[]; votes: Vote[]
}
type Rule = { requireAllToTakePart: boolean; requireUnanimity: boolean; defaultDeadlineDays: number }
type CircularList = { me: string | null; notice: string | null; rule: Rule; items: Circular[] }

const choiceText: Record<string, string> = { Yes: 'Ja', No: 'Nein', Abstain: 'Enthaltung' }
const dt = (s: string) => new Date(s).toLocaleString('de-AT', { dateStyle: 'medium', timeStyle: 'short' })
const localInput = (d: Date) => new Date(d.getTime() - d.getTimezoneOffset() * 60000).toISOString().slice(0, 16)

/** Circular resolutions in writing (Umlaufbeschluss): start, vote individually, see the result. */
export default function CircularResolutions({ onDecided }: { onDecided?: () => void }) {
  const [data, error, reload] = useLoad(() => api.get<CircularList>('/api/circulars'))
  const [showForm, setShowForm] = useState(false)
  const open = (data?.items ?? []).filter(c => c.status === 'Open')
  const closed = (data?.items ?? []).filter(c => c.status !== 'Open')

  const rule = data?.rule
  const ruleText = rule && `${rule.requireAllToTakePart ? 'Alle nicht befangenen Präsidiumsmitglieder müssen abstimmen' : 'Beschlussfähigkeit wie in der Sitzung'}, `
    + `${rule.requireUnanimity ? 'nur einstimmig' : 'einfache Mehrheit (bei Gleichstand entscheidet der Präsident)'}.`

  return (
    <Card title="Umlaufbeschlüsse" actions={!showForm && (data?.me ? <button className="secondary" onClick={() => setShowForm(true)}>Neuer Umlaufbeschluss</button> : data?.notice && <span className="muted">Neuer Umlaufbeschluss: noch nicht möglich, siehe Hinweis unten.</span>)}>
      <ErrorBox error={error} />
      {ruleText && <p className="muted">{ruleText} Das Beschlussdatum ist der Tag, an dem das Ergebnis feststeht.</p>}
      {data?.notice && <div className="notice"><p>{data.notice}</p></div>}
      {showForm && rule && <StartForm rule={rule} onDone={() => { setShowForm(false); reload() }} />}
      {open.length === 0 && !showForm && <p className="muted">Kein offener Umlaufbeschluss.</p>}
      {open.map(c => <OpenCircular key={c.id} c={c} me={data?.me ?? null} onVoted={() => { reload(); onDecided?.() }} />)}
      {closed.length > 0 && <>
        <h3>Abgeschlossen</h3>
        <table><tbody>{closed.map(c => (
          <tr key={c.id}>
            <td>{c.title}<div className="muted">{c.closedAt && date(c.closedAt)}</div></td>
            <td>{c.status === 'Decided' ? <Badge tone="ok">{c.resolutionLabel}</Badge> : <Badge tone="bad">nicht zustande gekommen</Badge>}
              {c.failureReason && <div className="muted">{c.failureReason}</div>}</td>
            <td className="hide-sm">{c.votes.length}/{c.eligible.length} Stimmen</td>
          </tr>))}</tbody></table>
      </>}
    </Card>
  )
}

function StartForm({ rule, onDone }: { rule: Rule; onDone: () => void }) {
  const [f, setF] = useState(() => ({
    title: '', text: '', deadline: localInput(new Date(Date.now() + rule.defaultDeadlineDays * 86400000)), all: false,
    conflicted: [] as string[], members: [] as string[], cashEntries: [] as string[],
  }))
  const [run, error, busy] = useAction(onDone)
  return (
    <div className="panel">
      <Field label="Antrag (Titel)"><input value={f.title} onChange={e => setF({ ...f, title: e.target.value })} /></Field>
      <Field label="Antragstext"><textarea rows={4} value={f.text} onChange={e => setF({ ...f, text: e.target.value })} /></Field>
      <Field label="Frist"><input type="datetime-local" value={f.deadline} onChange={e => setF({ ...f, deadline: e.target.value })} /></Field>
      <label className="check"><input type="checkbox" checked={f.all} onChange={e => setF({ ...f, all: e.target.checked })} />
        Geschäft mit einem Präsidiumsmitglied (Statuten § 15.3: Zustimmung aller nicht befangenen Mitglieder nötig)</label>
      <ConflictPicker value={f.conflicted} onChange={ids => setF({ ...f, conflicted: ids })} />
      <LinkPicker members={f.members} cashEntries={f.cashEntries} onChange={(members, cashEntries) => setF({ ...f, members, cashEntries })} />
      <ErrorBox error={error} />
      <div className="row">
        <button disabled={busy || !f.title || !f.text || !f.deadline} onClick={() => run(() => api.post('/api/circulars', {
          title: f.title, text: f.text, deadline: new Date(f.deadline).toISOString(), requiresAllPraesidium: f.all,
          conflictedMemberIds: f.conflicted, memberIds: f.members, cashEntryIds: f.cashEntries,
        }))}>Starten und Präsidium per E-Mail informieren</button>
        <button className="link" onClick={onDone}>Abbrechen</button>
      </div>
    </div>
  )
}

function OpenCircular({ c, me, onVoted }: { c: Circular; me: string | null; onVoted: () => void }) {
  const [run, error, busy] = useAction(onVoted)
  const myVote = c.votes.find(v => v.memberId === me)
  const expired = new Date(c.deadline) < new Date()
  const canVote = me != null && c.eligible.some(e => e.id === me) && !myVote && !expired
  const conflicted = me != null && c.conflicted.some(e => e.id === me)
  const vote = (choice: string) => run(() => api.post(`/api/circulars/${c.id}/votes`, { choice }))

  return (
    <div className="panel">
      <h3>{c.title} {c.requiresAllPraesidium && <Badge tone="warn">Statuten § 15.3</Badge>}</h3>
      <p className="pre">{c.text}</p>
      <p className="muted">Gestartet {dt(c.startedAt)} von {c.startedBy} · Frist {dt(c.deadline)}
        {c.conflicted.length > 0 && <> · befangen: {c.conflicted.map(x => x.label).join(', ')}</>}</p>
      {(c.members.length > 0 || c.cashEntries.length > 0) &&
        <p className="muted">Betrifft: {[...c.members, ...c.cashEntries].map(x => x.label).join('; ')}</p>}
      <ul className="votes">{c.eligible.map(e => {
        const v = c.votes.find(x => x.memberId === e.id)
        return <li key={e.id}>{e.label}: {v ? <><b>{choiceText[v.choice]}</b> <span className="muted">{dt(v.at)} ({v.actor})</span></> : <span className="muted">noch offen</span>}</li>
      })}</ul>
      {canVote && <div className="row">
        <button disabled={busy} onClick={() => vote('Yes')}>Ja</button>
        <button disabled={busy} className="secondary" onClick={() => vote('No')}>Nein</button>
        <button disabled={busy} className="secondary" onClick={() => vote('Abstain')}>Enthaltung</button>
      </div>}
      {expired && <p className="muted">Die Frist ist abgelaufen. Das Ergebnis wird in Kürze ermittelt.</p>}
      {myVote && <p className="ok">Deine Stimme: {choiceText[myVote.choice]}</p>}
      {conflicted && <p className="muted">Du bist befangen und stimmst nicht mit.</p>}
      <ErrorBox error={error} />
    </div>
  )
}
