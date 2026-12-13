import { useEffect, useState, type ReactElement } from 'react'
import { Link, NavLink, Route, Routes, useLocation, useNavigate } from 'react-router-dom'
import type { User } from 'oidc-client-ts'
import { finishSignIn, isFinance, isFinanceRead, isMember, isPraesidium, levelTried, roles, signIn, signInWithSecondFactor, signOut, useLevelMissing, userManager } from './auth'
import { getConfig } from './config'
import { BrandGroup, LegalLinks } from './ui'
import Dashboard from './pages/Dashboard'
import Members from './pages/Members'
import Application from './pages/Application'
import ConfirmApplication from './pages/ConfirmApplication'
import Resolutions from './pages/Resolutions'
import Meetings from './pages/Meetings'
import Fees from './pages/Fees'
import Cash from './pages/Cash'
import Receipts from './pages/Receipts'
import Inventory from './pages/Inventory'
import MyArea from './pages/MyArea'
import AccountLinks from './pages/AccountLinks'
import Audit from './pages/Audit'
import Auditors from './pages/Auditors'
import Offices from './pages/Offices'
import Handover from './pages/Handover'
import Settings from './pages/Settings'
import Tasks from './pages/Tasks'
import Applications from './pages/Applications'
import ApplicationDetail from './pages/ApplicationDetail'
import Onboarding from './pages/Onboarding'
import Privacy from './pages/Privacy'
import PrivacyInformation from './pages/PrivacyInformation'
import Takeover from './pages/Takeover'
import Archive from './pages/Archive'
import CompleteData from './pages/CompleteData'
import Help, { HelpButton } from './help/Help'
import Videos, { VideosNavLink } from './help/Clips'
import CircularMails from './pages/CircularMails'
import StopMails from './pages/StopMails'

function Callback({ onUser }: { onUser: (u: User) => void }) {
  const nav = useNavigate()
  useEffect(() => {
    finishSignIn().then(({ user, returnTo }) => { if (user) onUser(user); nav(returnTo, { replace: true }) })
  }, [nav, onUser])
  return <p className="center">Anmeldung …</p>
}

/** Shown instead of a page the roles of the person may not use (the API would answer with an error). */
function OnlyFor({ who }: { who: string }) {
  return (
    <div className="card">
      <p>Diese Seite ist nur für {who}.</p>
      <p><Link to="/">Zur Übersicht</Link></p>
    </div>
  )
}
const PRAESIDIUM = 'das Präsidium'
const FINANCE = 'das Präsidium und den Kassier'
const FINANCE_READ = 'das Präsidium, den Kassier und die Rechnungsprüfer/innen'
const only = (allowed: boolean, who: string, page: ReactElement) => allowed ? page : <OnlyFor who={who} />

/**
 * The login provider is asked for its address first (discovery). If that fails, the redirect never happens; without this
 * the click would end in an unhandled rejection and the page would look as if nothing had happened.
 */
function SignInButton() {
  const [busy, setBusy] = useState(false)
  const [failed, setFailed] = useState(false)
  const start = () => {
    setBusy(true)
    setFailed(false)
    signIn().catch(() => { setBusy(false); setFailed(true) })
  }
  return (
    <>
      <button onClick={start} disabled={busy}>{busy ? 'Anmeldung …' : 'Anmelden'}</button>
      {failed && <p className="warning" role="alert">Die Anmeldung ist gerade nicht erreichbar. Bitte versuche es in ein paar Minuten noch einmal.</p>}
    </>
  )
}

/** The API refused a request because the login was without the authenticator app (Auth:SecondFactor=Enforce). */
function SecondFactorNotice() {
  if (!useLevelMissing()) return null
  return (
    <div className="warning signin-again" role="alert">
      <p><strong>Bitte melde dich mit der Authenticator-App neu an.</strong></p>
      {levelTried()
        ? <p>Deine letzte Anmeldung gilt noch nicht als Anmeldung mit der App. Wenn du die App gerade erst eingerichtet hast, melde dich noch einmal an. Kommt diese Meldung danach wieder, wende dich an die Person, die eure Anmeldung betreut.</p>
        : <p>Mit deiner Funktion brauchst du hier einen Code aus der App. Deine jetzige Anmeldung ist noch ohne diesen Code. Nicht gespeicherte Eingaben gehen beim Anmelden verloren.</p>}
      <button onClick={() => signInWithSecondFactor()}>Neu anmelden</button>
    </div>
  )
}

export default function App() {
  const [user, setUser] = useState<User | null>(null)
  const [ready, setReady] = useState(false)
  const [menu, setMenu] = useState(false)
  const club = getConfig().clubName
  const path = useLocation().pathname.replace(/\/+$/, '')

  useEffect(() => {
    userManager().getUser().then(u => { setUser(u && !u.expired ? u : null); setReady(true) })
    const onLoaded = (u: User) => setUser(u)
    userManager().events.addUserLoaded(onLoaded)
    return () => userManager().events.removeUserLoaded(onLoaded)
  }, [])

  const r = roles(user)

  if (path === '/antrag') return <Application club={club} />
  if (path === '/antrag/bestaetigen') return <ConfirmApplication />
  const information = /^\/datenschutzinformation(?:\/(\d+))?$/.exec(path)
  if (information) return <PrivacyInformation club={club} number={information[1]} />
  if (path === '/meine-angaben') return <CompleteData />
  if (path === '/abmelden') return <StopMails club={club} />
  if (path === '/callback') return <Callback onUser={setUser} />
  if (!ready) return null
  if (!user)
    return (
      <div className="login">
        <BrandGroup big heading />
        <p>Vereinsverwaltung</p>
        <SignInButton />
        <LegalLinks />
      </div>
    )

  // In groups, because a Präsidium member sees every page; a group without a visible page has no heading.
  const groups: [string | null, [string, string, boolean][]][] = [
    [null, [
      ['/', 'Übersicht', true],
      // Everybody with a function needs it as well: the own account is linked to the member record there.
      ['/mein-bereich', 'Mein Bereich', isMember(r) || isFinanceRead(r)],
      ['/aufgaben', 'Aufgaben', isFinance(r)],
    ]],
    ['Mitglieder', [
      ['/mitglieder', 'Mitglieder', isPraesidium(r)],
      ['/antraege', 'Anträge', isPraesidium(r)],
      ['/onboarding', 'Onboarding', isPraesidium(r)],
      ['/rundschreiben', 'Rundschreiben', isPraesidium(r)],
      ['/zugaenge', 'Zugänge & DSGVO', isPraesidium(r)],
    ]],
    ['Finanzen', [
      ['/beitraege', 'Beiträge', isFinance(r)],
      ['/belege', 'Belege', isFinance(r)],
      ['/kassa', 'Kassa', isFinanceRead(r)],
      ['/pruefung', 'Rechnungsprüfung', isFinanceRead(r)],
    ]],
    ['Vereinsleitung', [
      ['/sitzungen', 'Sitzungen', isPraesidium(r)],
      ['/beschluesse', 'Beschlüsse', isPraesidium(r)],
      ['/funktionen', 'Funktionen & Meldungen', isPraesidium(r)],
      ['/rechnungspruefer', 'Rechnungsprüfer/innen', isPraesidium(r)],
      ['/uebergabe', 'Übergabe', isPraesidium(r)],
    ]],
    ['Verwaltung', [
      ['/inventar', 'Inventar', isPraesidium(r)],
      ['/papierarchiv', 'Papierarchiv', isPraesidium(r)],
      ['/uebernahme', 'Übernahme', isPraesidium(r)],
      ['/datenschutz', 'Datenschutz', isFinance(r)],
      ['/einstellungen', 'Einstellungen', isPraesidium(r)],
    ]],
    [null, [['/hilfe', 'Hilfe', true]]],
  ]

  return (
    <div className="shell">
      <header className="top">
        <button className="burger" onClick={() => setMenu(!menu)} aria-label="Menü" aria-expanded={menu}>☰</button>
        <BrandGroup />
        <span className="spacer" />
        <HelpButton roles={r} />
        <span className="muted user">{user.profile.name ?? user.profile.preferred_username}</span>
        <button className="link" onClick={() => signOut()}>Abmelden</button>
      </header>
      <nav className={menu ? 'open' : ''} onClick={() => setMenu(false)}>
        {groups.map(([title, links]) => [title, links.filter(l => l[2])] as const).filter(([, links]) => links.length > 0).map(([title, links], i) => (
          <div key={title ?? i} className="nav-group" role="group" aria-label={title ?? undefined}>
            {title && <p aria-hidden="true">{title}</p>}
            {links.map(([to, label]) => <NavLink key={to} to={to} end={!['/antraege', '/datenschutz', '/funktionen', '/uebergabe', '/rundschreiben'].includes(to)}>{label}</NavLink>)}
          </div>
        ))}
        <VideosNavLink roles={r} />
        <span className="spacer" />
        <LegalLinks />
      </nav>
      <main>
        <SecondFactorNotice />
        <Routes>
          <Route path="/" element={<Dashboard roles={r} />} />
          <Route path="/mitglieder" element={only(isPraesidium(r), PRAESIDIUM, <Members />)} />
          <Route path="/antraege" element={only(isPraesidium(r), PRAESIDIUM, <Applications />)} />
          <Route path="/antraege/:id" element={only(isPraesidium(r), PRAESIDIUM, <ApplicationDetail />)} />
          <Route path="/onboarding" element={only(isPraesidium(r), PRAESIDIUM, <Onboarding />)} />
          <Route path="/uebernahme" element={only(isPraesidium(r), PRAESIDIUM, <Takeover />)} />
          <Route path="/papierarchiv" element={only(isPraesidium(r), PRAESIDIUM, <Archive />)} />
          <Route path="/funktionen/*" element={only(isPraesidium(r), PRAESIDIUM, <Offices />)} />
          <Route path="/uebergabe/*" element={only(isPraesidium(r), PRAESIDIUM, <Handover />)} />
          <Route path="/rechnungspruefer" element={only(isPraesidium(r), PRAESIDIUM, <Auditors />)} />
          <Route path="/rundschreiben/*" element={only(isPraesidium(r), PRAESIDIUM, <CircularMails />)} />
          <Route path="/beitraege" element={only(isFinance(r), FINANCE, <Fees praesidium={isPraesidium(r)} />)} />
          <Route path="/belege" element={only(isFinance(r), FINANCE, <Receipts />)} />
          <Route path="/kassa" element={only(isFinanceRead(r), FINANCE_READ, <Cash canWrite={isFinance(r)} canClose={isPraesidium(r)} />)} />
          <Route path="/pruefung" element={only(isFinanceRead(r), FINANCE_READ, <Audit canAudit={r.includes('rechnungspruefer')} canAnswer={isFinance(r)} />)} />
          <Route path="/sitzungen" element={only(isPraesidium(r), PRAESIDIUM, <Meetings />)} />
          <Route path="/beschluesse" element={only(isPraesidium(r), PRAESIDIUM, <Resolutions />)} />
          {/* For everybody: a member sees the own tasks there, and the mail about a task links to it. */}
          <Route path="/aufgaben" element={<Tasks praesidium={isPraesidium(r)} />} />
          <Route path="/inventar" element={only(isPraesidium(r), PRAESIDIUM, <Inventory />)} />
          <Route path="/inventar/:id" element={only(isPraesidium(r), PRAESIDIUM, <Inventory />)} />
          <Route path="/mein-bereich" element={<MyArea />} />
          <Route path="/zugaenge" element={only(isPraesidium(r), PRAESIDIUM, <AccountLinks />)} />
          <Route path="/datenschutz/*" element={only(isFinance(r), FINANCE, <Privacy praesidium={isPraesidium(r)} />)} />
          <Route path="/einstellungen" element={only(isPraesidium(r), PRAESIDIUM, <Settings />)} />
          <Route path="/hilfe" element={<Help roles={r} />} />
          <Route path="/hilfe/:id" element={<Help roles={r} />} />
          <Route path="/videos" element={<Videos roles={r} />} />
        </Routes>
      </main>
    </div>
  )
}
