import { useEffect, useState } from 'react'
import { NavLink, Route, Routes, useLocation, useNavigate } from 'react-router-dom'
import type { User } from 'oidc-client-ts'
import { finishSignIn, isFinance, isFinanceRead, isMember, isPraesidium, levelTried, roles, signIn, signInWithSecondFactor, useLevelMissing, userManager } from './auth'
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
        <button onClick={() => signIn()}>Anmelden</button>
        <LegalLinks />
      </div>
    )

  const links: [string, string, boolean][] = [
    ['/', 'Übersicht', true],
    // Everybody with a function needs it as well: the own account is linked to the member record there.
    ['/mein-bereich', 'Mein Bereich', isMember(r) || isFinanceRead(r)],
    ['/mitglieder', 'Mitglieder', isPraesidium(r)],
    ['/antraege', 'Anträge', isPraesidium(r)],
    ['/onboarding', 'Onboarding', isPraesidium(r)],
    ['/uebernahme', 'Übernahme', isPraesidium(r)],
    ['/papierarchiv', 'Papierarchiv', isPraesidium(r)],
    ['/beitraege', 'Beiträge', isFinance(r)],
    ['/belege', 'Belege', isFinance(r)],
    ['/kassa', 'Kassa', isFinanceRead(r)],
    ['/pruefung', 'Prüfung', isFinanceRead(r)],
    ['/funktionen', 'Funktionen & Meldungen', isPraesidium(r)],
    ['/uebergabe', 'Übergabe', isPraesidium(r)],
    ['/rechnungspruefer', 'Rechnungsprüfer/innen', isPraesidium(r)],
    ['/sitzungen', 'Sitzungen', isPraesidium(r)],
    ['/beschluesse', 'Beschlüsse', isPraesidium(r)],
    ['/rundschreiben', 'Rundschreiben', isPraesidium(r)],
    ['/aufgaben', 'Aufgaben', isFinance(r)],
    ['/inventar', 'Inventar', isPraesidium(r)],
    ['/zugaenge', 'Zugänge & DSGVO', isPraesidium(r)],
    ['/datenschutz', 'Datenschutz', isFinance(r)],
    ['/einstellungen', 'Einstellungen', isPraesidium(r)],
    ['/hilfe', 'Hilfe', true],
  ]

  return (
    <div className="shell">
      <header className="top">
        <button className="burger" onClick={() => setMenu(!menu)} aria-label="Menü" aria-expanded={menu}>☰</button>
        <BrandGroup />
        <span className="spacer" />
        <HelpButton roles={r} />
        <span className="muted user">{user.profile.name ?? user.profile.preferred_username}</span>
        <button className="link" onClick={() => userManager().signoutRedirect()}>Abmelden</button>
      </header>
      <nav className={menu ? 'open' : ''} onClick={() => setMenu(false)}>
        {links.filter(l => l[2]).map(([to, label]) => <NavLink key={to} to={to} end={!['/antraege', '/datenschutz', '/funktionen', '/uebergabe', '/rundschreiben'].includes(to)}>{label}</NavLink>)}
        <VideosNavLink roles={r} />
        <span className="spacer" />
        <LegalLinks />
      </nav>
      <main>
        <SecondFactorNotice />
        <Routes>
          <Route path="/" element={<Dashboard roles={r} />} />
          <Route path="/mitglieder" element={<Members />} />
          {isPraesidium(r) && <>
            <Route path="/antraege" element={<Applications />} />
            <Route path="/antraege/:id" element={<ApplicationDetail />} />
            <Route path="/onboarding" element={<Onboarding />} />
            <Route path="/uebernahme" element={<Takeover />} />
            <Route path="/papierarchiv" element={<Archive />} />
            <Route path="/funktionen/*" element={<Offices />} />
            <Route path="/uebergabe/*" element={<Handover />} />
            <Route path="/rechnungspruefer" element={<Auditors />} />
            <Route path="/rundschreiben/*" element={<CircularMails />} />
          </>}
          {!isPraesidium(r) && ['/antraege/*', '/onboarding', '/uebernahme', '/papierarchiv', '/funktionen/*', '/uebergabe/*', '/rechnungspruefer', '/rundschreiben/*'].map(p =>
            <Route key={p} path={p} element={<p>Diese Seite ist nur für das Präsidium.</p>} />)}
          <Route path="/beitraege" element={<Fees praesidium={isPraesidium(r)} />} />
          <Route path="/belege" element={<Receipts />} />
          <Route path="/kassa" element={<Cash canWrite={isFinance(r)} canClose={isPraesidium(r)} />} />
          <Route path="/pruefung" element={<Audit canAudit={r.includes('rechnungspruefer')} canAnswer={isFinance(r)} />} />
          <Route path="/sitzungen" element={<Meetings />} />
          <Route path="/beschluesse" element={<Resolutions />} />
          <Route path="/aufgaben" element={<Tasks praesidium={isPraesidium(r)} />} />
          <Route path="/inventar" element={<Inventory />} />
          <Route path="/inventar/:id" element={<Inventory />} />
          <Route path="/mein-bereich" element={<MyArea />} />
          <Route path="/zugaenge" element={<AccountLinks />} />
          <Route path="/datenschutz/*" element={isFinance(r) ? <Privacy praesidium={isPraesidium(r)} /> : <p>Diese Seite ist nur für das Präsidium.</p>} />
          <Route path="/einstellungen" element={<Settings />} />
          <Route path="/hilfe" element={<Help roles={r} />} />
          <Route path="/hilfe/:id" element={<Help roles={r} />} />
          <Route path="/videos" element={<Videos roles={r} />} />
        </Routes>
      </main>
    </div>
  )
}
