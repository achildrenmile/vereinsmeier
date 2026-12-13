import { Link } from 'react-router-dom'
import { api, date, eur } from '../api'
import { isFinance, isPraesidium } from '../auth'
import type { ListItem } from '../applications/model'
import { ApprovalTile } from '../cash/Approvals'
import { AssemblyLetterWarnings } from '../governance/AssemblyLetters'
import { HandoverWarnings } from '../handover/Panels'
import { EndingAttention } from '../members/Ending'
import InventoryAttention from '../inventory/InventoryAttention'
import { OfficeWarnings } from '../offices/Panels'
import { memberTypes, typePlural } from '../memberTypes'
import { base, type Overview } from '../takeover/model'
import { TaskTile } from '../tasks/Panels'
import { Card, useLoad } from '../ui'
import type { AuditorOverview } from './Auditors'
import type { UnsentNotices } from './Fees'
import type { ReviewStatus } from '../privacy/model'
import { base as archive, type Overview as ArchiveOverview } from '../archive/model'
import type { FormerLogin } from './AccountLinks'

type Member = { status: string; type: string }
type Claim = { status: string; amount: number; paidAmount: number; year: number }

export default function Dashboard({ roles }: { roles: string[] }) {
  const year = new Date().getMonth() >= 9 ? new Date().getFullYear() + 1 : new Date().getFullYear()
  const [members] = useLoad(() => (isPraesidium(roles) ? api.get<Member[]>('/api/members') : Promise.resolve([])), [roles.join()])
  const [applications] = useLoad(() => (isPraesidium(roles) ? api.get<ListItem[]>('/api/membership-applications') : Promise.resolve([])), [roles.join()])
  const [takeover] = useLoad(() => (isPraesidium(roles) ? api.get<Overview>(base) : Promise.resolve(null)), [roles.join()])
  const [claims] = useLoad(() => (isFinance(roles) ? api.get<Claim[]>(`/api/fees/claims?year=${year}`) : Promise.resolve([])), [roles.join()])
  const [receipts] = useLoad(() => (isFinance(roles) ? api.get<unknown[]>('/api/receipts?status=Pending') : Promise.resolve([])), [roles.join()])
  const [unmatched] = useLoad(() => (isFinance(roles) ? api.get<unknown[]>('/api/fees/bank-transactions/unmatched') : Promise.resolve([])), [roles.join()])

  const [unsent] = useLoad(() => (isFinance(roles) ? api.get<UnsentNotices[]>('/api/fees/unsent-notices') : Promise.resolve([])), [roles.join()])

  const welcome = !isPraesidium(roles) && !isFinance(roles)
  const [me] = useLoad(() => (welcome ? api.get<{ member: unknown }>('/api/me') : Promise.resolve(null)), [roles.join()])

  const [auditors] = useLoad(() => (isPraesidium(roles) ? api.get<AuditorOverview>('/api/auditors') : Promise.resolve(null)), [roles.join()])

  const [review] = useLoad(() => (isPraesidium(roles) ? api.get<ReviewStatus>('/api/privacy/reviews/status') : Promise.resolve(null)), [roles.join()])

  const [paper] = useLoad(() => (isPraesidium(roles) ? api.get<ArchiveOverview>(archive) : Promise.resolve(null)), [roles.join()])
  const [former] = useLoad(() => (isPraesidium(roles) ? api.get<FormerLogin[]>('/api/account-links/former') : Promise.resolve([])), [roles.join()])
  const security = review?.security.filter(c => c.overdue) ?? []
  const waiting = paper?.batches.filter(b => b.waitingTooLong > 0) ?? []
  const logins = former?.filter(l => l.open).length ?? 0

  const active = members?.filter(m => m.status === 'Active') ?? []
  const legacy = members?.filter(m => m.status === 'Applied').length ?? 0
  const unpaid = applications?.filter(a => a.status === 'Accepted').length ?? 0
  const open = claims?.filter(c => c.status === 'Open') ?? []
  return (
    <>
    {isPraesidium(roles) && <OfficeWarnings />}
    {isPraesidium(roles) && <HandoverWarnings />}
    {review != null && (review.state !== 'Current' || security.length > 0) && <Card title="Datenschutz" actions={<Link className="tap" to="/datenschutz/pruefung">Zur Jahresprüfung</Link>}>
      {review.state !== 'Current' && <p className="warning">{review.message}</p>}
      {security.map(c => <p key={c.kind} className="warning">{c.message}</p>)}
    </Card>}
    {logins > 0 && <Card title="Logins ehemaliger Mitglieder" actions={<Link className="tap" to="/zugaenge">Zu den Zugängen</Link>}>
      <p className="warning">{logins === 1 ? 'Ein Login ist' : `${logins} Logins sind`} im Anmeldedienst noch zu sperren oder zu löschen.</p>
    </Card>}
    {paper != null && (paper.removalsOpen > 0 || waiting.length > 0) && <Card title="Papierarchiv" actions={<Link className="tap" to="/papierarchiv">Zum Papierarchiv</Link>}>
      {paper.removalsOpen > 0 && <p className="warning">{paper.removalsOpen === 1 ? 'Eine Datei konnte' : `${paper.removalsOpen} Dateien konnten`} noch nicht gelöscht werden.</p>}
      {waiting.map(b => <p key={b.id} className="warning">Stapel „{b.name}“: {b.waitingTooLong === 1 ? 'Eine Unterlage wartet' : `${b.waitingTooLong} Unterlagen warten`} seit mehr als {paper.openReminderDays} Tagen auf eine Entscheidung.</p>)}
    </Card>}
    {isPraesidium(roles) && <AssemblyLetterWarnings />}
    {auditors != null && auditors.warnings.length > 0 && <Card title="Rechnungsprüfung" actions={<Link className="tap" to="/rechnungspruefer">Zu den Rechnungsprüfer/innen</Link>}>
      {auditors.warnings.map(w => <p key={w} className="warning">{w}</p>)}
    </Card>}
    {isPraesidium(roles) && <EndingAttention />}
    {isPraesidium(roles) && <InventoryAttention />}
    <div className="tiles">
      {isPraesidium(roles) && <>
        <Card title="Mitglieder"><p className="big">{active.length}</p><p className="muted">{memberTypes.map(t => `${active.filter(m => m.type === t).length} ${typePlural(t)}`).join(', ')}</p></Card>
        <Card title="Offene Anträge">
          <p className="big">{applications?.filter(a => a.status === 'Applied').length ?? '–'}</p>
          {unpaid > 0 && <p className="muted">{unpaid} angenommen, Zahlung offen</p>}
          {legacy > 0 && <p className="muted">Ältere Anträge unter <Link to="/mitglieder">Mitglieder</Link>: {legacy}</p>}
          <Link className="tap" to="/antraege">Zu den Anträgen</Link>
        </Card>
        {takeover?.deletesAt && <Card title="Noch nicht übernommene Personen">
          <p className="big">{takeover.open + takeover.members}</p>
          <p className={takeover.deletionSoon ? 'error' : 'muted'}>Aus den alten Listen. Nicht übernommene Daten werden am {date(takeover.deletesAt)} gelöscht.</p>
          <Link className="tap" to="/uebernahme">Zur Übernahme</Link>
        </Card>}
      </>}
      {isFinance(roles) && <>
        <Card title={`Beiträge ${year} offen`}><p className="big">{open.length}</p><p className="muted">{eur(open.reduce((s, c) => s + c.amount - c.paidAmount, 0))}</p><p className="muted">Beitragsjahr {year}. Ab Oktober zählt schon das nächste Jahr.</p></Card>
        {unsent != null && unsent.length > 0 && <Card title="Vorschreibung nicht versendet">
          {unsent.map(u => <p key={u.year} className="warning">{u.mails + u.letters} für {u.year}, {eur(u.outstanding)} offen. <Link className="tap" to={`/beitraege?jahr=${u.year}`}>Versenden</Link></p>)}
          <p className="muted">Ohne Vorschreibung laufen keine Fristen, und es gehen keine Erinnerungen hinaus.</p>
        </Card>}
        <ApprovalTile praesidium={isPraesidium(roles)} />
        <Card title="Belege zu prüfen"><p className="big">{receipts?.length ?? '–'}</p></Card>
        <Card title="Zahlungen ohne Zuordnung"><p className="big">{unmatched?.length ?? '–'}</p></Card>
      </>}
      <TaskTile roles={roles} />
      {welcome && <Card title="Willkommen">
        <p>Du bist angemeldet. Deine Daten, Beiträge und Ausleihen findest du unter <Link to="/mein-bereich">Mein Bereich</Link>.</p>
        {me && !me.member && <p>Dein Zugang ist noch nicht mit deinem Mitgliedseintrag verknüpft. Frage unter <Link to="/mein-bereich">Mein Bereich</Link> die Verknüpfung an.</p>}
        {roles.includes('rechnungspruefer') && <p>Als Rechnungsprüfer/in kannst du die <Link to="/kassa">Kassa</Link> und die <Link to="/pruefung">Rechnungsprüfung</Link> öffnen.</p>}
      </Card>}
    </div>
    </>
  )
}
