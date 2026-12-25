import { useState } from 'react'
import { api } from '../api'
import { typeShort } from '../memberTypes'
import { Badge, Card, ErrorBox, Field, useAction, useLoad } from '../ui'
import Motions from '../governance/Motions'
import { AgendaSuggestions } from '../offices/Panels'
import { AssemblyLetters } from '../governance/AssemblyLetters'
import { ArrearsSuggestions, type MeetingDetail as Detail, MeetingRecord, MeetingResolutionForm, NotStarted, useStarted } from '../governance/MeetingExtras'
import { MeetingTasks, TaskAgendaSuggestions } from '../tasks/Panels'

type Meeting = { id: string; body: string; startsAt: string; location: string | null; onlineLink: string | null; agenda: string[]; invitationSentAt: string | null; invitedCount: number; notInvitedCount: number | null; presentMemberIds: string[]; votingTypes: string[] | null; closedAt: string | null }

const bodyText = (b: string) => (b === 'GeneralAssembly' ? 'Generalversammlung' : 'Präsidiumssitzung')
const dt = (s: string) => new Date(s).toLocaleString('de-AT', { dateStyle: 'medium', timeStyle: 'short' })

export default function Meetings() {
  const [list, error, reload] = useLoad(() => api.get<Meeting[]>('/api/meetings'))
  const [rules] = useLoad(() => api.get<{ generalAssemblyNoticeDays: number }>('/api/meetings/rules'))
  const [open, setOpen] = useState<Meeting | null>(null)
  const [f, setF] = useState({ body: 'Praesidium', startsAt: '', location: '', onlineLink: '', agenda: '' })
  const [claims, setClaims] = useState<{ claimId: string; text: string }[]>([])
  const [run, actionError, busy] = useAction(reload)
  const agenda = f.agenda.split('\n').map(s => s.trim()).filter(Boolean)
  const add = (line: string) => setF({ ...f, agenda: [f.agenda.trimEnd(), line].filter(Boolean).join('\n') })

  return (
    <>
      <Card title="Neue Sitzung">
        <div className="grid2">
          <Field label="Art"><select value={f.body} onChange={e => setF({ ...f, body: e.target.value })}>
            <option value="Praesidium">Präsidiumssitzung</option><option value="GeneralAssembly">Generalversammlung</option></select></Field>
          <Field label="Beginn"><input type="datetime-local" value={f.startsAt} onChange={e => setF({ ...f, startsAt: e.target.value })} /></Field>
          <Field label="Ort"><input value={f.location} onChange={e => setF({ ...f, location: e.target.value })} /></Field>
          <Field label="Online-Link"><input value={f.onlineLink} onChange={e => setF({ ...f, onlineLink: e.target.value })} /></Field>
        </div>
        <Field label="Tagesordnung (ein Punkt pro Zeile)"><textarea rows={5} value={f.agenda} onChange={e => setF({ ...f, agenda: e.target.value })} /></Field>
        {f.body === 'GeneralAssembly' && <AgendaSuggestions on={f.startsAt.slice(0, 10)} agenda={f.agenda} onAdd={add} />}
        {f.body === 'Praesidium' && <ArrearsSuggestions agenda={f.agenda} onAdd={s => { add(s.text); setClaims([...claims.filter(c => c.claimId !== s.claimId), s]) }} />}
        {f.body === 'Praesidium' && <TaskAgendaSuggestions agenda={f.agenda} onAdd={lines => add(lines.join('\n'))} />}
        {f.body === 'GeneralAssembly' && <p className="muted">Die Einladung geht an alle aktiven Mitglieder (auch Förder- und Ehrenmitglieder) und muss mindestens {rules?.generalAssemblyNoticeDays ?? '…'} Tage vorher raus.</p>}
        <ErrorBox error={actionError} />
        <button disabled={busy} onClick={() => run(async () => {
          const start = new Date(f.startsAt)
          // Also empty while the browser has only a part of the date or an impossible one.
          if (Number.isNaN(start.getTime())) throw new Error('Bitte bei „Beginn“ Datum und Uhrzeit eintragen.')
          await api.post('/api/meetings', {
            body: f.body, startsAt: start.toISOString(), location: f.location || null, onlineLink: f.onlineLink || null,
            agenda,
            // An item that was rewritten or removed is not connected with the claim any more.
            agendaClaims: f.body === 'Praesidium' ? claims.map(c => ({ claimId: c.claimId, item: agenda.indexOf(c.text) })).filter(c => c.item >= 0) : [],
          })
        })}>Anlegen</button>
      </Card>
      <Card title="Sitzungen">
        <ErrorBox error={error} />
        <table><tbody>{(list ?? []).map(m => (
          <tr key={m.id} className="clickable" onClick={() => setOpen(m)}>
            <td className="wrap">{dt(m.startsAt)}</td><td className="wrap">{bodyText(m.body).replace(/(?=sitzung|versammlung)/, '\u00ad')}</td>
            <td>{m.closedAt ? <Badge>abgeschlossen</Badge> : m.invitationSentAt ? <><Badge tone="ok">eingeladen ({m.invitedCount})</Badge>{(m.notInvitedCount ?? 0) > 0 && <div><Badge tone="warn">Brief nötig ({m.notInvitedCount})</Badge></div>}</> : <Badge tone="warn">nicht eingeladen</Badge>}</td>
          </tr>))}</tbody></table>
      </Card>
      {open && <MeetingDetail key={open.id} m={open} onDone={() => { setOpen(null); reload() }} onChange={reload} />}
    </>
  )
}

function MeetingDetail({ m, onDone, onChange }: { m: Meeting; onDone: () => void; onChange: () => void }) {
  const [preview] = useLoad(() => api.get<{ text: string; invitees: number }>(`/api/meetings/${m.id}/invitation-preview`))
  const [present, setPresent] = useState<string[]>(m.presentMemberIds)
  const [version, setVersion] = useState(0)
  const [detail, detailError] = useLoad(() => api.get<Detail>(`/api/meetings/${m.id}/detail`), [m.id, version])
  const [run, error, busy] = useAction(() => setVersion(v => v + 1))
  const started = useStarted(m.startsAt)
  const toggle = (id: string) => setPresent(p => (p.includes(id) ? p.filter(x => x !== id) : [...p, id]))

  return (
    <Card title={`${bodyText(m.body)} ${dt(m.startsAt)}`} actions={<button className="link" onClick={onDone}>Schließen</button>}>
      {!m.invitationSentAt && preview && <>
        <h3>Einladung ({preview.invitees} Empfänger)</h3>
        <pre className="preview">{preview.text}</pre>
        <button disabled={busy} onClick={() => run(async () => { await api.post(`/api/meetings/${m.id}/invite`); onDone() })}>Einladung per E-Mail senden</button>
      </>}
      {m.invitationSentAt && !m.closedAt && m.body === 'GeneralAssembly' && <AssemblyLetters meetingId={m.id} onChange={onChange} />}
      {m.closedAt && m.notInvitedCount != null && <p className="muted">{m.invitedCount} eingeladen, {m.notInvitedCount} ohne vermerkte Einladung (Stand beim Abschluss)</p>}
      {m.invitationSentAt && !m.closedAt && <>
        <h3>Anwesenheit</h3>
        <div className="checks">{(detail?.invitees ?? []).map(x => (
          <label key={x.id} className="check"><input type="checkbox" disabled={!started} checked={present.includes(x.id)} onChange={() => toggle(x.id)} />
            <span>{x.name} <span className="muted">{m.body === 'Praesidium' ? x.function : typeShort(x.type)}</span></span></label>))}</div>
        {!started && <NotStarted startsAt={m.startsAt} what="Anwesenheit speichern ist" />}
        <button className="secondary" disabled={busy || !started} onClick={() => run(() => api.put(`/api/meetings/${m.id}/attendance`, present))}>Anwesenheit speichern</button>
        <MeetingResolutionForm meetingId={m.id} startsAt={m.startsAt} body={m.body} votingTypes={m.votingTypes} detail={detail} onSaved={() => setVersion(v => v + 1)} />
      </>}
      {m.body === 'GeneralAssembly' && <Motions meetingId={m.id} closed={m.closedAt != null} />}
      {m.invitationSentAt && <MeetingRecord meetingId={m.id} startsAt={m.startsAt} version={version} onClosed={onDone} />}
      {m.invitationSentAt && <MeetingTasks meetingId={m.id} agenda={m.agenda} version={version} />}
      <ErrorBox error={error ?? detailError} />
    </Card>
  )
}
