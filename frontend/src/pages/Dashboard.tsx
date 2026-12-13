import { Link } from 'react-router-dom'
import { api, date, eur } from '../api'
import { isFinance, isPraesidium } from '../auth'
import type { ListItem } from '../applications/model'
import { OfficeWarnings } from '../offices/Panels'
import { memberTypes, typePlural } from '../memberTypes'
import { base, type Overview } from '../takeover/model'
import { Card, useLoad } from '../ui'
import type { AuditorOverview } from './Auditors'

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

  const welcome = !isPraesidium(roles) && !isFinance(roles)
  const [me] = useLoad(() => (welcome ? api.get<{ member: unknown }>('/api/me') : Promise.resolve(null)), [roles.join()])

  const [auditors] = useLoad(() => (isPraesidium(roles) ? api.get<AuditorOverview>('/api/auditors') : Promise.resolve(null)), [roles.join()])

  const active = members?.filter(m => m.status === 'Active') ?? []
  const legacy = members?.filter(m => m.status === 'Applied').length ?? 0
  const unpaid = applications?.filter(a => a.status === 'Accepted').length ?? 0
  const open = claims?.filter(c => c.status === 'Open') ?? []
  return (
    <>
    {isPraesidium(roles) && <OfficeWarnings />}
    {auditors != null && auditors.warnings.length > 0 && <Card title="Rechnungsprüfung" actions={<Link className="tap" to="/rechnungspruefer">Zu den Rechnungsprüfer/innen</Link>}>
      {auditors.warnings.map(w => <p key={w} className="warning">{w}</p>)}
    </Card>}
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
        <Card title="Belege zu prüfen"><p className="big">{receipts?.length ?? '–'}</p></Card>
        <Card title="Zahlungen ohne Zuordnung"><p className="big">{unmatched?.length ?? '–'}</p></Card>
      </>}
      {welcome && <Card title="Willkommen">
        <p>Du bist angemeldet. Deine Daten, Beiträge und Ausleihen findest du unter <Link to="/mein-bereich">Mein Bereich</Link>.</p>
        {me && !me.member && <p>Dein Zugang ist noch nicht mit deinem Mitgliedseintrag verknüpft. Frage unter <Link to="/mein-bereich">Mein Bereich</Link> die Verknüpfung an.</p>}
        {roles.includes('rechnungspruefer') && <p>Als Rechnungsprüfer/in kannst du die <Link to="/kassa">Kassa</Link> und die <Link to="/pruefung">Rechnungsprüfung</Link> öffnen.</p>}
      </Card>}
    </div>
    </>
  )
}
